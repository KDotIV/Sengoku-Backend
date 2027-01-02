using System.Net;
using Azure.Messaging.ServiceBus;
using GraphQL.Client.Http;
using Newtonsoft.Json;
using Npgsql;
using Sengoku.Observability;
using SengokuDispatcher.Library.Models.Messaging;
using SengokuProvider.Library.Models.Common;
using SengokuProvider.Library.Services.Common;

namespace SengokuDispatcher.Library.Handlers;

internal enum MessageOutcome { Completed, Abandoned, InvalidCommand, InvalidPlayerIntake, PlayerIntakeFailed, IntakeFailed, TeamEntrantUnsupported, CountryDiscoveryDisabled }

internal static class MessageOperation
{
    private static readonly TimeSpan RenewalWindow = TimeSpan.FromMinutes(30);

    public static async Task Listen(ServiceBusClient client, string? queue, ILogger log,
        Func<ProcessMessageEventArgs, Task> callback, CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(queue)) throw new InvalidOperationException("An intake queue is required.");
        await using var processor = client.CreateProcessor(queue, new ServiceBusProcessorOptions
        {
            AutoCompleteMessages = false,
            MaxConcurrentCalls = 1,
            PrefetchCount = 0,
            // The SDK owns lock renewal. Don't also renew manually or lock work behind a long scan.
            MaxAutoLockRenewalDuration = RenewalWindow
        });
        processor.ProcessMessageAsync += callback;
        processor.ProcessErrorAsync += args =>
        {
            log.LogError("Intake broker error at {Source} on {Queue} ({ErrorType}).",
                args.ErrorSource, args.EntityPath, args.Exception.GetType().Name);
            return Task.CompletedTask;
        };
        await processor.StartProcessingAsync(stoppingToken);
        try { await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally { await processor.StopProcessingAsync(CancellationToken.None); }
    }

    public static async Task Run<T>(OperationLogger logger, ILogger log, string title, ProcessMessageEventArgs args,
        IServiceScopeFactory scopes, Func<IServiceProvider, ICommand, CancellationToken, Task<MessageOutcome>> process,
        bool hasReceipt = false) where T : class, IServiceBusCommand
    {
        var traceParent = args.Message.ApplicationProperties.TryGetValue("traceparent", out var parent) ? parent as string : null;
        using var operation = logger.Begin(title, OperationFields.Of(("MessageId", args.Message.MessageId),
            ("DeliveryCount", args.Message.DeliveryCount)), traceParent, forceNew: true);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(args.CancellationToken);
        // The SDK stops renewing at its deadline. Do not continue processing indefinitely
        // after that point, even if it has not yet reported a lost lock.
        lifetime.CancelAfter(RenewalWindow);
        Task LockLost(MessageLockLostEventArgs _) => lifetime.CancelAsync();
        args.MessageLockLostAsync += LockLost;
        var ct = lifetime.Token;
        try
        {
            ct.ThrowIfCancellationRequested();
            MessageOutcome result;
            var command = Parse<T>(args.Message);
            if (command == null)
                result = hasReceipt ? MessageOutcome.InvalidPlayerIntake : MessageOutcome.InvalidCommand;
            else
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    result = await process(scope.ServiceProvider, command, ct);
                }
                // Receipt acquisition, lease loss and completion have their own recovery contract.
                catch (Exception ex) when (!hasReceipt && ex is not OperationCanceledException &&
                    ex is not ServiceBusException { Reason: ServiceBusFailureReason.MessageLockLost or ServiceBusFailureReason.SessionLockLost })
                {
                    ct.ThrowIfCancellationRequested();
                    OperationLog.Failure(ex);
                    var outcome = ex is UnsupportedTeamIntakeException ? MessageOutcome.TeamEntrantUnsupported
                        : Retryable(ex) ? MessageOutcome.Abandoned : MessageOutcome.IntakeFailed;
                    if (await TrySettle(args, outcome, log, ct)) throw;
                    return;
                }
            }

            ct.ThrowIfCancellationRequested();
            if (result != MessageOutcome.Completed) operation.Reject(result.ToString());
            if (await TrySettle(args, result, log, ct) && result == MessageOutcome.Completed)
                operation.Complete();
        }
        catch (Exception ex)
        {
            operation.Fail(ex);
            throw;
        }
        finally { args.MessageLockLostAsync -= LockLost; }
    }

    private static ICommand? Parse<T>(ServiceBusReceivedMessage message) where T : class, IServiceBusCommand
    {
        try
        {
            return JsonConvert.DeserializeObject<T>(message.Body.ToString(), new CommandSerializer())?.Command;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or NotImplementedException or OverflowException or FormatException)
        {
            OperationLog.Failure(ex);
            return null;
        }
    }

    private static bool Retryable(Exception error) => error switch
    {
        // ReadIntakePage wraps exhausted downloads. Inspect only that single dependency
        // boundary and preserve the original exception rather than retrying every wrapper.
        ApplicationException { InnerException: IncompleteIntakeException or JsonException } => true,
        ApplicationException { InnerException: GraphQLHttpRequestException graph } => Transient(graph.StatusCode),
        ApplicationException { InnerException: HttpRequestException transport } => Transient(transport.StatusCode),
        IncompleteIntakeException or TimeoutException => true,
        GraphQLHttpRequestException ex => Transient(ex.StatusCode),
        HttpRequestException ex => Transient(ex.StatusCode),
        NpgsqlException { IsTransient: true } or ServiceBusException { IsTransient: true } => true,
        _ => false
    };

    private static bool Transient(HttpStatusCode? status) => status is null or HttpStatusCode.RequestTimeout
        or HttpStatusCode.TooManyRequests || (int)status is >= 500 and <= 599;

    private static async Task<bool> TrySettle(ProcessMessageEventArgs args, MessageOutcome outcome, ILogger log, CancellationToken ct)
    {
        try
        {
            switch (outcome)
            {
                case MessageOutcome.Completed:
                    await args.CompleteMessageAsync(args.Message, ct);
                    break;
                case MessageOutcome.Abandoned:
                    await args.AbandonMessageAsync(args.Message, cancellationToken: ct);
                    break;
                default:
                    await args.DeadLetterMessageAsync(args.Message, outcome.ToString(), cancellationToken: ct);
                    break;
            }
        }
        catch (Exception ex)
        {
            // A lost acknowledgement is ambiguous. Throwing with an unsettled message causes
            // the SDK to abandon it automatically, even when AutoCompleteMessages is false.
            OperationLog.Current?.Fail(ex);
            OperationLog.Event("Message.SettlementUnknown", ("Settlement", outcome.ToString()));
            log.LogError("Unconfirmed {Settlement} for intake message {MessageId} ({ErrorType}).",
                outcome, args.Message.MessageId, ex.GetType().Name);
            return false;
        }
        OperationLog.Event("Message.Settled", ("Settlement", outcome switch
        {
            MessageOutcome.Completed => "Completed",
            MessageOutcome.Abandoned => "Abandoned",
            _ => "DeadLettered"
        }));
        return true;
    }
}
