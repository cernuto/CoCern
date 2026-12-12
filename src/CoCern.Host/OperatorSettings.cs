using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoCern.Contracts;
using CoCern.Core;
using CoCern.Domain;
using static CoCern.Domain.JsonFields;
using static CoCern.Domain.Replies;

namespace CoCern.Host;

/// <summary>Hub-local, allowlisted scheduling overrides. Never expose or rewrite the configuration tree.</summary>
internal static class OperatorSettings
{
    internal sealed record Values(int ArchiveAfterDays, int BackgroundRetentionDays, int SnoozeBoundaries, int AttentionMaxHoldMinutes);

    private sealed record Changes(int? ArchiveAfterDays = null, int? BackgroundRetentionDays = null, int? SnoozeBoundaries = null, int? AttentionMaxHoldMinutes = null)
    {
        public bool IsValid() => ArchiveAfterDays is not (< 0 or > RelayLimits.MaxArchiveAfterDays)
            && BackgroundRetentionDays is not (< 0 or > 3650)
            && SnoozeBoundaries is not (< 1 or > RelayLimits.MaxAttentionSnoozeBoundaries)
            && AttentionMaxHoldMinutes is not (< 1 or > RelayLimits.MaxAttentionMaxHoldMinutes);

        public Values ApplyTo(Values basis) => new(ArchiveAfterDays ?? basis.ArchiveAfterDays, BackgroundRetentionDays ?? basis.BackgroundRetentionDays,
            SnoozeBoundaries ?? basis.SnoozeBoundaries, AttentionMaxHoldMinutes ?? basis.AttentionMaxHoldMinutes);

        public Changes Overlay(Changes basis) => new(ArchiveAfterDays ?? basis.ArchiveAfterDays, BackgroundRetentionDays ?? basis.BackgroundRetentionDays,
            SnoozeBoundaries ?? basis.SnoozeBoundaries, AttentionMaxHoldMinutes ?? basis.AttentionMaxHoldMinutes);
    }

    private sealed record Receipt(long Version, DateTimeOffset At, string Principal, string RequestKey, string Digest, Values Before, Values After);
    private sealed record Ledger(long Version, Changes Overrides, Receipt[] History);
    private const int HistoryLimit = 64;
    private const int LedgerByteLimit = 512 * 1024;

    internal static Task<RelayReply> RunAsync(IServiceProvider services, RelayCaller caller, string tool, JsonObject args, CancellationToken cancellationToken)
    {
        if (!caller.IsAdministrator) return Task.FromResult(Error(RelayErrorCodes.AdministratorRequired));
        cancellationToken.ThrowIfCancellationRequested();
        var state = services.GetRequiredService<State>();
        return Task.FromResult(tool switch
        {
            RelayTools.SettingsGet => state.Read(services),
            RelayTools.SettingsUpdate => state.Update(caller, args),
            _ => Error(RelayErrorCodes.UnknownTool)
        });
    }

    // One instance per hub. The SQLite owner is the only running writer. Preview and apply share a lock
    // so a concurrent apply cannot invalidate the revision check before the atomic file replacement.
    internal sealed class State
    {
        private readonly Lock gate = new();
        private readonly string path;
        private readonly Values configured;
        private Ledger ledger;
        internal Values Effective { get; }

        public State(IConfiguration configuration, IHostEnvironment environment)
        {
            path = RelayHostBuilderExtensions.DatabasePath(configuration, environment) + ".operator-settings.json";
            configured = new(configuration.GetValue("Relay:Board:ArchiveAfterDays", RelayLimits.DefaultArchiveAfterDays),
                configuration.GetValue("Relay:Activity:BackgroundRetentionDays", 1),
                configuration.GetValue("Relay:Attention:SnoozeBoundaries", RelayLimits.DefaultAttentionSnoozeBoundaries),
                configuration.GetValue("Relay:Attention:MaxHoldMinutes", RelayLimits.DefaultAttentionMaxHoldMinutes));
            ledger = Load();
            Effective = ledger.Overrides.ApplyTo(configured);
            if (Effective.BackgroundRetentionDays < 0)
                throw new InvalidOperationException("Relay:Activity:BackgroundRetentionDays must be nonnegative.");
        }

        internal RelayReply Read(IServiceProvider services)
        {
            var features = new
            {
                attention = services.GetRequiredService<AttentionOptions>().Enabled,
                orders = services.GetRequiredService<OrderOptions>().Enabled,
                feedback = services.GetRequiredService<FeedbackOptions>().Enabled,
                tokens = services.GetRequiredService<TokenOptions>().Enabled,
                search = services.GetService<IFullTextSearch>()?.Enabled == true,
                embeddings = services.GetService<ISentenceEmbeddings>()?.Enabled == true,
                analytics = services.GetService<IAnalyticsQueries>() is not null,
                documents = services.GetService<DocCacheTool>() is not null
            };
            lock (gate)
            {
                var next = ledger.Overrides.ApplyTo(configured);
                return Ok(new
                {
                    version = ledger.Version, features, effective = Wire(Effective), overrides = Wire(ledger.Overrides),
                    afterRestart = Wire(next), restartRequired = next != Effective,
                    latestChange = ledger.History.LastOrDefault() is { } last ? new { at = last.At, principal = last.Principal } : null
                }, ledger.Version);
            }
        }

        internal RelayReply Update(RelayCaller caller, JsonObject args)
        {
            // Input types and bounds are checked by RelayRequestGuard before dispatch.
            var patch = new Changes(Optional(args, "archiveAfterDays"), Optional(args, "backgroundRetentionDays"),
                Optional(args, "snoozeBoundaries"), Optional(args, "attentionMaxHoldMinutes"));
            var expectedVersion = Number(args, "expectedVersion", -1);
            var requestId = Text(args, "requestId");
            if (!patch.IsValid() || patch == new Changes() || expectedVersion < 0 || string.IsNullOrWhiteSpace(requestId))
                return Error(RelayErrorCodes.InvalidArguments);
            var apply = IsTrue(args, "apply");
            var words = Text(args, "humanWords");
            var previewId = Text(args, "previewId");
            if (apply && (string.IsNullOrWhiteSpace(words) || words.Length > RelayLimits.MaxDecisionHumanWordsLength || previewId.Length == 0))
                return Error(RelayErrorCodes.InvalidArguments, new { message = "Apply requires the previewId and the person's exact authorization in humanWords." });

            var repositoryId = Text(args, "repositoryId");
            var requestKey = Hash(new { caller.PrincipalId, repositoryId, requestId });
            var digest = Hash(new { expectedVersion, patch, previewId, words });
            lock (gate)
            {
                if (ledger.History.FirstOrDefault(item => item.RequestKey == requestKey) is { } saved)
                    return apply && saved.Digest == digest ? Applied(saved) : Error(RelayErrorCodes.RequestConflict);
                if (expectedVersion != ledger.Version) return VersionConflict(ledger.Version);
                if (ledger.Version >= long.MaxValue - 1) return Error(RelayErrorCodes.CapacityExceeded);

                var before = ledger.Overrides.ApplyTo(configured);
                var after = patch.ApplyTo(before);
                var id = OperatorPreview.Id(caller, RelayTools.SettingsUpdate, new { repositoryId, expectedVersion, patch, before, after });
                if (!apply) return Ok(new
                {
                    previewId = id, version = expectedVersion, applied = false, scope = "hub", effective = Wire(Effective),
                    before = Wire(before), afterRestart = Wire(after), restartRequired = after != Effective,
                    archiveEffect = patch.ArchiveAfterDays is null ? null : after.ArchiveAfterDays == 0
                        ? "Archive only when boards near capacity." : "Eligible completed tasks may leave active boards. They remain readable by ID.",
                    activityEffect = patch.BackgroundRetentionDays is null ? null : after.BackgroundRetentionDays == 0
                        ? "Disable early rollup of background status reads." : "Rollup permanently replaces older raw background status reads with totals.",
                    message = "Applying saves these overrides for the next hub startup. Confirm the change with the person before applying."
                }, expectedVersion);
                if (!SecretEquals(id, previewId)) return Error(RelayErrorCodes.InvalidArguments, new { field = "previewId" });

                var receipt = new Receipt(expectedVersion + 1, DateTimeOffset.UtcNow, caller.PrincipalId, requestKey, digest, before, after);
                var next = new Ledger(receipt.Version, patch.Overlay(ledger.Overrides), [.. ledger.History.TakeLast(HistoryLimit - 1), receipt]);
                try { Save(next); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return Error(RelayErrorCodes.StorageFailure, new { message = "Could not save the hub settings." });
                }
                ledger = next;
                return Applied(receipt);
            }
        }

        private static RelayReply Applied(Receipt receipt) => Ok(new
        {
            applied = true, version = receipt.Version, at = receipt.At, scope = "hub", before = Wire(receipt.Before),
            afterRestart = Wire(receipt.After), message = "Saved for the next hub startup. Use settings_get to check the current effective values."
        }, receipt.Version);

        private static int? Optional(JsonObject args, string name) => args.ContainsKey(name) ? (int)Math.Clamp(Number(args, name, -1), -1, int.MaxValue) : null;
        private static string Hash(object value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
        private static JsonNode? Wire(object value) => JsonSerializer.SerializeToNode(value, JsonSerializerOptions.Web);

        private Ledger Load()
        {
            try
            {
                using var file = File.OpenRead(path);
                if (file.Length <= LedgerByteLimit && JsonSerializer.Deserialize<Ledger>(file) is
                    { Version: > 0 and < long.MaxValue, Overrides: not null, History.Length: > 0 and <= HistoryLimit } saved && saved.Overrides.IsValid()
                    && saved.History.All(item => item is not null) && saved.History[^1].Version == saved.Version)
                    return saved;
                throw new InvalidDataException("Invalid hub operator settings.");
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                return new(0, new(), []);
            }
        }

        private void Save(Ledger next)
        {
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(file, next);
                    if (file.Length > LedgerByteLimit) throw new IOException("Operator settings exceed their storage budget.");
                    file.Flush(flushToDisk: true);
                }
                File.Move(temp, path, overwrite: true);
            }
            catch
            {
                File.Delete(temp);
                throw;
            }
        }
    }
}
