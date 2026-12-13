using Dapper;
using Npgsql;
using NpgsqlTypes;

namespace LocalEnvironment;

internal static class JunesBracketCatalogChecks
{
    private const string Read = "SELECT * FROM public.junes_bracket_catalog_v1(p_parent_ids => @parents)";
    private static readonly string[] Columns =
    [
        "tournament_id", "bracket_id", "game_id", "edition_id", "is_online", "venue_country", "online_region",
        "status", "bracket_completed_at", "tournament_completed_at", "observed_at", "bracket_starts_at",
        "tournament_starts_at", "tournament_ends_at", "venue_state"
    ];
    private static readonly string[] Types =
    [
        "bigint", "bigint", "integer", "bigint", "boolean", "text", "text", "text", "timestamp with time zone",
        "timestamp with time zone", "timestamp with time zone", "timestamp with time zone", "timestamp with time zone",
        "timestamp with time zone", "text"
    ];

    private sealed record Bracket(long Parent, long Id, int? Game, long? Edition, string? Country, string? State,
        string? Status, DateTime? Observed, DateTime? Starts, DateTime? ParentStarts, DateTime? ParentEnds);

    // Program has already excluded remote databases and persistent snapshots.
    public static async Task Run(NpgsqlConnection db)
    {
        await using var transaction = await db.BeginTransactionAsync();
        Check(await db.ExecuteScalarAsync<bool>("""
            SELECT provolatile = 's' AND NOT prosecdef
            FROM pg_proc WHERE oid = 'public.junes_bracket_catalog_v1(bigint[])'::regprocedure
            """, transaction: transaction), "must be STABLE and security invoker");

        // A repeated wall-clock time at the US fall transition, read from a non-hour-offset zone.
        await db.ExecuteAsync("""
            SET LOCAL TIME ZONE 'Asia/Kathmandu';
            INSERT INTO public.addresses(id,address) VALUES
                (918101,'12 Synthetic Venue Road'),(918102,'34 Synthetic Venue Road');
            INSERT INTO public.events(id,link_id,event_name,url_slug,address_id,country_code,addr_state,
                online_tournament,has_offline_events,start_time,end_time,last_updated) VALUES
                (918001,918201,'Local','tournament/local',918101,'us','ny',false,true,
                    '2020-11-01 05:00','2020-11-01 06:00','2020-11-02 12:00'),
                (918002,918202,'Online','tournament/online',NULL,'US','NY',true,false,NULL,NULL,'2020-11-02 12:00'),
                (918003,918203,'Hybrid','tournament/hybrid',918102,'fr','NY',true,true,
                    '2020-11-03 15:00',NULL,'2020-11-02 12:00'),
                (918004,918204,'No brackets','tournament/none',NULL,NULL,NULL,true,false,
                    '2020-11-05 12:00',NULL,'2020-11-02 12:00');
            INSERT INTO public.tournament_links(id,event_link,game_id,url_slug,start_time,end_time,startgg_state,last_updated) VALUES
                (918304,918201,33945,'tournament/local/event/second','2020-11-01 01:30-05',NULL,'ACTIVE','2020-11-01 06:35'),
                (918302,918201,33945,'tournament/local/event/first','2020-11-01 01:30-04','2020-11-01 06:00+00','COMPLETED','2020-11-01 06:05'),
                (918305,918201,1900000001,'tournament/local/event/unlisted',NULL,NULL,'3','2020-11-01 07:00'),
                (918301,918202,43868,'tournament/online/event/main',NULL,NULL,'CANCELED','2020-11-02 10:00'),
                (918300,918203,48548,'tournament/hybrid/event/main',NULL,NULL,'CANCELLED','2020-11-02 11:00');
            """, transaction: transaction);

        var rows = await ReadBatch(918204, 918203, 918202, 918201, long.MaxValue);
        Check(rows.Select(row => row.Id).SequenceEqual([918302L, 918304L, 918305L, 918301L, 918300L]),
            "return every real sibling ordered by parent and child, excluding missing and empty parents");
        var edition = await db.QuerySingleAsync<long>("""
            SELECT edition_id::bigint FROM public.event_feed_editions WHERE link_id = 918201
            """, transaction: transaction);
        var first = rows[0];
        Check(first is { Parent: 918201, Game: 33945, Country: "US", State: "NY", Status: "COMPLETED" }
            && first.Edition == edition && rows[1].Edition == edition && rows[1].Game == first.Game,
            "distinguish parent, edition, game and sibling identities");
        Check(first.ParentStarts == Utc(5, 0) && first.ParentEnds == Utc(6, 0) && first.Observed == Utc(6, 5)
            && first.Starts == Utc(5, 30) && rows[1].Starts == Utc(6, 30) && rows[1].Status == "ACTIVE",
            "preserve historical UTC clocks, including late brackets and the child's own observation time");
        Check(rows[2] is { Game: 1900000001, Status: null, Starts: null },
            "preserve unlisted games and unknown clocks without interpreting numeric state");
        Check(rows[3] is { Country: null, State: null, Status: "CANCELLED", ParentStarts: null, ParentEnds: null }
            && rows[4] is { Country: "FR", State: null, Status: "CANCELLED", ParentEnds: null },
            "separate online, hybrid and non-US venue evidence and normalize explicit cancellations");
        Check((await ReadBatch(long.MaxValue)).Count == 0, "out-of-range parent IDs cannot alias real parents");
        Check((await ReadBatch(Enumerable.Range(918201, 250).Select(id => (long)id).ToArray())).Count == 5,
            "accept the full parent batch");

        await db.ExecuteAsync("""
            UPDATE public.events SET country_code='ZZ' WHERE link_id=918201;
            UPDATE public.events SET country_code=' us ', addr_state='XX' WHERE link_id=918203;
            """, transaction: transaction);
        var uncertain = await ReadBatch(918201, 918203);
        Check(uncertain[0] is { Country: null, State: null } && uncertain[^1] is { Country: "US", State: null },
            "preserve unknown venue codes, including two-letter placeholders");

        await db.ExecuteAsync("""
            UPDATE public.tournament_links SET game_id=43868, startgg_state='completed',
                start_time=NULL, last_updated='2020-11-01 08:15' WHERE id=918302;
            UPDATE public.events SET country_code='USA' WHERE link_id=918201;
            DELETE FROM public.tournament_links WHERE id=918304;
            """, transaction: transaction);
        var revised = await ReadBatch(918201);
        Check(revised.Count == 2 && revised[0] is { Id: 918302, Game: 43868, Starts: null, Status: null,
            Country: null, State: null } && revised[0].Observed == Utc(8, 15) && revised[1].Id == 918305,
            "return corrections without inventing cancellations, country or state");

        foreach (var invalid in new Array?[]
        {
            null, Array.Empty<long>(), new long[] { 0 }, new long[] { -1 }, new long?[] { 918201, null },
            new long[,] { { 918201, 918202 } }, new long[] { 918201, 918201 }, Enumerable.Range(1, 251).Select(i => (long)i).ToArray()
        })
            await RejectBatch(invalid, PostgresErrorCodes.InvalidParameterValue);

        await db.ExecuteAsync("""
            INSERT INTO public.tournament_links(id,event_link,game_id,url_slug,last_updated)
            SELECT 20000000 + i,918204,33945,'tournament/none/event/' || i,'2020-11-02 12:00'
            FROM generate_series(1,8192) AS i
            """, transaction: transaction);
        Check(await db.ExecuteScalarAsync<int>("SELECT count(*)::int FROM public.junes_bracket_catalog_v1(ARRAY[918204]::bigint[])",
            transaction: transaction) == 8192, "accept the full row budget");
        await RejectBatch(new long[] { 918204, 918203 }, PostgresErrorCodes.ProgramLimitExceeded);
        await transaction.RollbackAsync();
        Console.WriteLine("PASS Junes bracket catalog identities, nullable evidence, UTC clocks, corrections and batch limits.");

        NpgsqlCommand Command(Array? parents)
        {
            var command = new NpgsqlCommand(Read, db, transaction);
            command.Parameters.Add("parents", NpgsqlDbType.Array | NpgsqlDbType.Bigint).Value = (object?)parents ?? DBNull.Value;
            return command;
        }

        async Task<List<Bracket>> ReadBatch(params long[] parents)
        {
            await using var command = Command(parents);
            await using var reader = await command.ExecuteReaderAsync();
            var fields = Enumerable.Range(0, reader.FieldCount);
            Check(fields.Select(reader.GetName).SequenceEqual(Columns) && fields.Select(reader.GetDataTypeName).SequenceEqual(Types),
                "expose exactly the versioned columns and PostgreSQL types");
            var batch = new List<Bracket>();
            while (await reader.ReadAsync())
            {
                Check(reader.IsDBNull(4) && reader.IsDBNull(6) && reader.IsDBNull(8) && reader.IsDBNull(9),
                    "never infer bracket format, competition region or actual completion from parent and schedule fields");
                batch.Add(new Bracket(reader.GetInt64(0), reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetInt32(2),
                    reader.IsDBNull(3) ? null : reader.GetInt64(3), Text(5), Text(14), Text(7), Clock(10), Clock(11), Clock(12), Clock(13)));
            }
            return batch;

            string? Text(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
            DateTime? Clock(int index) => reader.IsDBNull(index) ? null : reader.GetDateTime(index);
        }

        async Task RejectBatch(Array? parents, string sqlState)
        {
            await transaction.SaveAsync("invalid_batch");
            await using var command = Command(parents);
            try
            {
                await command.ExecuteScalarAsync();
                throw new InvalidOperationException($"Junes bracket catalog accepted a batch requiring SQLSTATE {sqlState}.");
            }
            catch (PostgresException ex) when (ex.SqlState == sqlState)
            {
                await transaction.RollbackAsync("invalid_batch");
                await transaction.ReleaseAsync("invalid_batch");
            }
        }
    }

    private static DateTime Utc(int hour, int minute) => new(2020, 11, 1, hour, minute, 0, DateTimeKind.Utc);

    private static void Check(bool valid, string reason)
    {
        if (!valid) throw new InvalidOperationException("Junes bracket catalog must " + reason + ".");
    }
}
