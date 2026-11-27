using Azure.Messaging.ServiceBus;
using SengokuDispatcher.Library.Services.Common.Interfaces;
using Sengoku.Observability;

namespace SengokuDispatcher.Library.Services.Common;

public sealed class AzureBusApiService(ServiceBusClient client, ILogger<AzureBusApiService> logger) : IAzureBusApiService
{
    public async Task<bool> SendBatchAsync(string? queueName, string messages)
    {
        if (string.IsNullOrWhiteSpace(queueName) || string.IsNullOrWhiteSpace(messages))
        {
            logger.LogWarning("Cannot publish a command without a queue and payload.");
            return false;
        }
        try
        {
            await using var sender = client.CreateSender(queueName);
            using var batch = await sender.CreateMessageBatchAsync();
            var message = new ServiceBusMessage(messages) { ContentType = "application/json" };
            if (System.Diagnostics.Activity.Current?.Id is { } traceParent)
                message.ApplicationProperties["traceparent"] = traceParent;
            if (!batch.TryAddMessage(message))
            {
                throw new InvalidOperationException("Command exceeds the Service Bus message size limit.");
            }
            await sender.SendMessagesAsync(batch);
            logger.LogInformation($"Published command {message.MessageId} to {queueName}");
            return true;
        }
        catch (ServiceBusException ex)
        {
            OperationLog.Failure(ex);
            logger.LogError($"Publishing to {queueName} failed ({ex.Reason}, transient: {ex.IsTransient})");
            throw;
        }
    }
}
