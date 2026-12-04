using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoCern.Adapter.Node;
using CoCern.Contracts;

namespace CoCern.Adapter;

internal sealed record NativeHookContext(string Provider, string NativeId, string Cwd, string? DisplayTitle = null);

// Constructed only for a private enrolled or token-file connection. Hook verification belongs to the
// client integration; raw MCP arguments never construct a context here.
internal sealed class NativeJoin(string folder, AdapterOptions options, RelayForwarder forwarder) : IAsyncDisposable
{
    private readonly CancellationTokenSource stopping = new();
    // A chat's tool calls report as the model's; this binding's own checks do not, whichever process runs them. The native opening envelopes go untagged either way.
    private readonly RelayForwarder modelCalls = forwarder.ForNativeCalls(CallOrigins.Mcp), ownChecks = forwarder.Tagged(CallOrigins.Node);
    internal string PrivateFolder => folder;
    internal AdapterOptions WakeOptions => BackgroundOptions(options);
    // The private waiter/watcher has a fixed inbox/status protocol and uses the same pin and credential.
    internal static AdapterOptions BackgroundOptions(AdapterOptions connection) => new(connection.BaseUri.AbsoluteUri, connection.Token, signalR: connection.SignalR)
        { PinnedFingerprint = connection.PinnedFingerprint };
    private readonly ConcurrentDictionary<string, (string Session, SessionHints Keeper)> hints = new();
    private readonly SessionHints inboxWaitHints = new(options);
    internal TimeSpan Budget { get; init; } = TimeSpan.FromSeconds(15);
    internal Func<string, string, string?> RootProof { get; init; } = (cwd, root) => ProtectedCheckoutRoot.ProveOrNull(cwd, root);

    internal sealed class Refused(string code) : IOException(code) { internal string Code { get; } = code; }
    private sealed record Intent(string Provider, string NativeId, string Cwd, string? Repository = null);
    private sealed record StartupIntent(string Scope, string Provider, string NativeId, string Cwd, DateTimeOffset CapturedAt);
    private sealed record Invocation(string Id, string Tool, JsonElement Args)
    {
        internal bool LegacyWire { get; set; }
    }
    // The forwarder reports untyped gateway errors as hub_error; only retry registration, never the user's tool.
    private static bool Transient(string code) => code is "hub_timeout" or "hub_unavailable" or "Unavailable" or "hub_error" or "rate_limited" or "native_generation_advanced"
        or NativeJoinBinding.LegacyBindingBusy;

    private string CredentialScope()
    {
        var node = NodeState.HasIdentityFiles(folder);
        var scope = node ? NodeState.NativeCredentialIdentity(folder) : LocalWakeConnection.NativeCredentialIdentity(folder);
        if (scope is null || scope != NativeJoinBinding.CredentialDigest(node ? "node" : "local", options.BaseUri.AbsoluteUri, options.PinnedFingerprint, options.Token))
            throw new Refused("native_private_connection_required");
        return scope;
    }

    private string IntentDir(string scope) => Path.Combine(folder, "native-pending-" + scope);
    private string StartupIntentPath(string scope, string provider) => Path.Combine(folder, "native-startup-intent-" + provider + "-" + scope + ".json");
    private static void SafeDirectory(string path, bool create)
    {
        for (DirectoryInfo? p = new(path); p is not null; p = p.Parent)
            if (p.Exists && p.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new Refused("native_private_folder_required");
        if (create) Directory.CreateDirectory(path);
    }

    internal async Task<SessionHandle> EnsureAsync(NativeHookContext context, CancellationToken ct) =>
        (await EnsureBoundAsync(context, null, ct)).Handle;

    // SessionStart is a local intent, not a request to create an idle directory entry.
    internal async Task RecordPendingAsync(NativeHookContext context, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, stopping.Token);
        timeout.CancelAfter(Budget);
        var cancel = timeout.Token;
        if (context.Provider is not ("claude" or "codex") || context.NativeId is not { Length: 32 or 36 } ||
            !Guid.TryParseExact(context.NativeId, context.NativeId.Length == 32 ? "N" : "D", out var id)) throw new Refused("native_capture_required");
        var checkout = await Task.Run(() => NativeCheckout.Inspect(context.Cwd), cancel).WaitAsync(cancel);
        var scope = CredentialScope();
        SafeDirectory(folder, false);
        var path = StartupIntentPath(scope, context.Provider);
        await using var membership = await NativeJoinBinding.LockAsync(Path.ChangeExtension(path, ".lock"), cancel);
        if (CredentialScope() != scope) throw new Refused("native_private_connection_required");
        if (File.Exists(path))
        {
            if (!NodeState.IsPrivateFile(path) || new FileInfo(path).Length > 65536 ||
                JsonSerializer.Deserialize<StartupIntent>(File.ReadAllBytes(path)) is not { } saved || saved.Scope != scope || saved.Provider != context.Provider)
                throw new IOException("The pending native intent cannot be verified.");
        }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new StartupIntent(scope, context.Provider, id.ToString("D"), checkout.Root, DateTimeOffset.UtcNow));
        if (bytes.Length > 65536) throw new Refused("native_capture_required");
        NodeState.WritePrivately(path, bytes);
    }

    // Read-only diagnostic hint from this connection's private, bounded pending-intent store.
    // It authorizes neither a repository nor a native join, and never probes the hub.
    internal string? LatestPendingWorkspace(string provider = "codex")
    {
        try
        {
            if (provider is not ("codex" or "claude")) return null;
            var scope = CredentialScope();
            SafeDirectory(folder, false);
            var startup = StartupIntentPath(scope, provider);
            if (File.Exists(startup))
            {
                if (!NodeState.IsPrivateFile(startup) || new FileInfo(startup).Length > 65536) return null;
                var capture = JsonSerializer.Deserialize<StartupIntent>(File.ReadAllBytes(startup));
                if (capture is null || capture.Scope != scope || capture.Provider != provider || !Guid.TryParseExact(capture.NativeId, "D", out _) ||
                    capture.Cwd is not { Length: > 0 and <= 32768 } || !Path.IsPathFullyQualified(capture.Cwd) || capture.Cwd.Any(char.IsControl) ||
                    capture.CapturedAt < DateTimeOffset.UtcNow.AddDays(-1) || capture.CapturedAt > DateTimeOffset.UtcNow.AddMinutes(5)) return null;
                return CredentialScope() == scope ? capture.Cwd : null;
            }
            // Compatibility with an older helper's pending intent, still scoped and read-only.
            var directory = IntentDir(scope);
            SafeDirectory(directory, false);
            if (!Directory.Exists(directory)) return null;
            var paths = Directory.EnumerateFiles(directory, "*.json").Take(513).ToArray();
            if (paths.Length > 512) return null;
            foreach (var path in paths.OrderByDescending(File.GetLastWriteTimeUtc))
            {
                if (!NodeState.IsPrivateFile(path) || new FileInfo(path).Length > 65536 ||
                    File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddDays(-1)) continue;
                var intent = JsonSerializer.Deserialize<Intent>(File.ReadAllBytes(path));
                if (intent is null || intent.Provider != provider || !Guid.TryParseExact(intent.NativeId, "D", out _) ||
                    intent.Cwd is not { Length: > 0 and <= 32768 } || !Path.IsPathFullyQualified(intent.Cwd) || intent.Cwd.Any(char.IsControl) ||
                    Path.GetFileName(path) != NativeCheckout.Hash(JsonSerializer.Serialize(intent with { Repository = null })) + ".json") continue;
                return CredentialScope() == scope ? intent.Cwd : null;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or JsonException) { }
        return null;
    }

    // Stop/background hooks may observe an already joined chat, never create one.
    internal async Task<bool> HasEstablishedAsync(NativeHookContext context, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, stopping.Token);
        timeout.CancelAfter(Budget);
        var cancel = timeout.Token;
        try
        {
            if (context.Provider is not ("claude" or "codex") || !Guid.TryParse(context.NativeId, out var id)) return false;
            var workspace = await Task.Run(() => NativeCheckout.Inspect(context.Cwd).Root, cancel).WaitAsync(cancel);
            var scope = CredentialScope();
            var chat = new ChatLocation(context.Provider, id.ToString("D"));
            // The chat's binding in any checkout (it may have moved since its last join), or an older per-checkout binding not yet adopted.
            bool Dispatched() => NativeJoinBinding.DispatchSnapshot(folder).Any(handle => handle.Chat == chat);
            var directory = IntentDir(scope);
            SafeDirectory(directory, false);
            var name = NativeCheckout.Hash(JsonSerializer.Serialize(new Intent(context.Provider, id.ToString("D"), workspace)));
            var stripe = Path.Combine(directory, name[..2] + ".lock");
            if (!Directory.Exists(directory) || !File.Exists(stripe)) return Dispatched();
            await using var membership = await NativeJoinBinding.LockAsync(stripe, cancel, existingOnly: true);
            if (CredentialScope() != scope) return false;
            try
            {
                await using var binding = await NativeJoinBinding.AcquireEstablishedAsync(folder, context.Provider, id.ToString("D"),
                    Environment.MachineName, workspace, cancel, resolveCheckout: (_, _) => Task.FromResult(workspace));
                return binding.CurrentHandle is not null;
            }
            // Not established in this checkout, or established in several repositories: any one dispatched binding of the chat keeps its waiter.
            catch (IOException) { return Dispatched(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or JsonException or OperationCanceledException) { return false; }
    }

    internal async Task<JsonElement> WithEstablishedSigningBindingAsync(NativeHookContext context, Func<NativeJoinBinding, JsonElement> sign,
        CancellationToken ct, Func<string, CancellationToken, Task<string>>? resolveCheckout = null, Func<Task>? verifyRegistration = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, stopping.Token);
        timeout.CancelAfter(Budget);
        var cancel = timeout.Token;
        try
        {
            cancel.ThrowIfCancellationRequested();
            if (context.Provider is not ("claude" or "codex") || context.NativeId is not { Length: 32 or 36 } ||
                !Guid.TryParseExact(context.NativeId, context.NativeId.Length == 32 ? "N" : "D", out var id)) throw new Refused("native_capture_required");
            var workspace = resolveCheckout is null
                ? await Task.Run(() => NativeCheckout.SigningRoot(context.Cwd), cancel).WaitAsync(cancel)
                : await resolveCheckout(context.Cwd, cancel);
            var scope = CredentialScope();
            var directory = IntentDir(scope);
            var intent = new Intent(context.Provider, id.ToString("D"), workspace);
            var name = NativeCheckout.Hash(JsonSerializer.Serialize(intent));
            var stripe = Path.Combine(directory, name[..2] + ".lock");
            var existingOnly = verifyRegistration is not null && File.Exists(stripe);
            if (!existingOnly && verifyRegistration is not null) await verifyRegistration();
            SafeDirectory(directory, !existingOnly);
            Func<string, CancellationToken, Task<string>>? knownCheckout = resolveCheckout is null ? null : (_, _) => Task.FromResult(workspace);
            for (var mayJoin = true; ; mayJoin = false)
            {
                try
                {
                    // The stripe stays held through established lookup and MAC issuance. Missing
                    // state alone permits the genuine hook to join; corrupt or ambiguous state does not.
                    await using var membership = await NativeJoinBinding.LockAsync(stripe, cancel, existingOnly);
                    if (CredentialScope() != scope) throw new Refused("native_private_connection_required");
                    await using var binding = await NativeJoinBinding.AcquireEstablishedAsync(folder, context.Provider, id.ToString("D"),
                        Environment.MachineName, workspace, cancel, resolveCheckout: knownCheckout);
                    if (verifyRegistration is not null)
                    {
                        await verifyRegistration();
                        // Recheck the original event directory after the exchange. A worktree move during
                        // preparation must not turn a lease on the previous checkout into a stamp.
                        var current = resolveCheckout is null
                            ? await Task.Run(() => NativeCheckout.SigningRoot(context.Cwd), cancel).WaitAsync(cancel)
                            : await resolveCheckout(context.Cwd, cancel);
                        if (current != workspace) throw new IOException("The native event checkout changed while preparing the inbox call.");
                        if (CredentialScope() != scope) throw new Refused("native_private_connection_required");
                    }
                    cancel.ThrowIfCancellationRequested();
                    return sign(binding);
                }
                catch (NativeJoinBinding.MissingEstablishedBinding) when (mayJoin)
                {
                    // Release the stripe before EnsureBound takes the same lease. The outer deadline
                    // covers initial lookup, a single bounded join and the final signing lookup.
                    if (verifyRegistration is not null) await verifyRegistration();
                    if (CredentialScope() != scope) throw new Refused("native_private_connection_required");
                    await EnsureBoundAsync(context, null, cancel);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested) { throw new Refused("native_binding_busy"); }
    }

    private async Task<(SessionHandle Handle,string? Request)> EnsureBoundAsync(NativeHookContext context, Invocation? invocation, CancellationToken ct, bool retry = true, string? expectedGeneration = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, stopping.Token);
        timeout.CancelAfter(Budget);
        var cancel = timeout.Token;
        cancel.ThrowIfCancellationRequested();
        if (context.Provider is not ("claude" or "codex") || context.NativeId is not { Length: 32 or 36 } ||
            !Guid.TryParseExact(context.NativeId, context.NativeId.Length == 32 ? "N" : "D", out var id)) throw new Refused("native_capture_required");
        var root = await Task.Run(() => NativeCheckout.SigningRoot(context.Cwd), cancel).WaitAsync(cancel);
        if (options.Repository is { Length: > 0 } configuredRepository && !CoCern.Contracts.NativeGitOrigin.ValidRepositoryHint(configuredRepository))
            throw new IOException("The configured repository ID is invalid.");
        NativeCheckout? checkout = null;
        JsonElement Preflight(string? repository) => (checkout ??= NativeCheckout.InspectRoot(root)).Preflight(options.BaseUri.IsLoopback, repository);
        var intent = new Intent(context.Provider, id.ToString("D"), root);
        var scope = CredentialScope();
        var directory = IntentDir(scope);
        SafeDirectory(directory, true);
        var path = Path.Combine(directory, NativeCheckout.Hash(JsonSerializer.Serialize(intent)) + ".json");

        var delay = TimeSpan.FromMilliseconds(250);
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            // Fixed stripes bound lock-file count even for terminally denied startup events.
            await using (var intentLock = await NativeJoinBinding.LockAsync(Path.Combine(directory, Path.GetFileName(path)[..2] + ".lock"), cancel))
            try
            {
                if (CredentialScope() != scope) throw new Refused("native_private_connection_required");
                if (File.Exists(path))
                {
                    if (!NodeState.IsPrivateFile(path) || new FileInfo(path).Length > 65536 ||
                        JsonSerializer.Deserialize<Intent>(File.ReadAllBytes(path)) is not { } saved || (saved with { Repository = null }) != (intent with { Repository = null }))
                        throw new IOException("The pending native intent cannot be verified.");
                    intent = saved;
                }
                else
                {
                    await using var capacity = await NativeJoinBinding.LockAsync(Path.Combine(directory, "capacity.lock"), cancel);
                    if (Directory.EnumerateFiles(directory, "*.json").Take(512).Count() >= 512) throw new Refused("native_pending_capacity");
                    NodeState.WritePrivately(path, JsonSerializer.SerializeToUtf8Bytes(intent));
                }
                // A chat that already has a binding (for this checkout, or for another checkout of the same repository) keeps that binding's
                // repository: a process-wide repository hint or a preflight refusal never strands a working chat. Any open it makes still
                // carries this checkout's evidence, naming that repository, which the hub resolves and authorizes again (CheckedNativeResolution).
                // Only a chat with no binding here asks the hub's preflight which repository its checkout is.
                string repo;
                var openingHint = options.Repository;
                if (NativeJoinBinding.KnownRepository(folder, intent.Provider, intent.NativeId, Environment.MachineName, root,
                    () => Preflight(options.Repository).GetProperty("nativePreflight")) is { } known)
                {
                    repo = known;
                    openingHint = known;
                }
                else
                {
                    var resolution = await forwarder.ForwardAsync(RelayTools.SessionOpen, Preflight(openingHint), cancel);
                    // A process-wide repository hint (COCERN_REPOSITORY, e.g. one Connect wrote for another repository) confines the hub to that
                    // repository's clone, so a checkout of a different repository is refused. The checkout's own evidence is the truth for a native
                    // chat: ask once more without the hint, and open with that evidence. The hub still resolves it and checks the credential's access.
                    if (!resolution.Ok && resolution.Code == RelayErrorCodes.RepositoryDenied && options.Repository is not null)
                    {
                        var bare = Preflight(null);
                        var retried = await forwarder.ForwardAsync(RelayTools.SessionOpen, bare, cancel);
                        if (retried.Ok) { resolution = retried; openingHint = null; }
                    }
                    if (!resolution.Ok) throw new Refused(resolution.Code);
                    if (resolution.Code != "Ok" || resolution.Version is null || resolution.Data is not { } data ||
                        ChatLocators.Text(data, "repositoryId") is not { Length: > 0 and <= RelayLimits.MaxIdentifierLength } resolved || resolved.Any(char.IsControl))
                        throw new Refused("invalid_hub_reply");
                    repo = resolved;
                }
                if (intent.Repository is not null && intent.Repository != repo) throw new Refused("native_repository_changed");
                if (intent.Repository is null)
                {
                    intent = intent with { Repository = repo };
                    NodeState.WritePrivately(path, JsonSerializer.SerializeToUtf8Bytes(intent));
                }
                await using var binding = await NativeJoinBinding.AcquireAsync(folder, intent.Provider, intent.NativeId, Environment.MachineName, repo, root, cancel);
                if (!forwarder.MatchesNativeBinding(binding)) throw new Refused("native_private_connection_required");
                if (expectedGeneration is not null && binding.Generation != expectedGeneration) throw new Refused("native_stamp_invalid");
                var handle = binding.CurrentHandle;
                var client = new ChatLocation(intent.Provider, intent.NativeId);
                if (handle is not null)
                {
                    // Verify the exact durable handle, never resume a nearby session by chat name or repo.
                    var probe = await ownChecks.ProbeNativeAsync(binding, cancel);
                    if (!probe.Ok && probe.Version is not null && probe.Code == RelayErrorCodes.SessionUnknown) handle = null;
                    else if (!probe.Ok) throw new Refused(probe.Code);
                    else if (probe.Version is null || !SessionHandoff.IsSessionReply(RelayTools.GetStatus, JsonSerializer.SerializeToElement(new { sessionId = handle.SessionId }), probe))
                        throw new Refused("native_handle_unverified");
                    // Verified live: this binding, not an older one the chat used in another checkout, is the one to dispatch.
                    if (handle is not null)
                    {
                        binding.Confirm();
                        RefreshLabel(binding, probe);
                        handle = binding.CurrentHandle!;
                    }
                }
                // A chat that moved to another checkout of this repository keeps its binding and its session. The same frozen open tells the hub,
                // with this checkout's evidence (checked again by the hub) and protected root, and the hub answers with the chat's live session.
                if (handle is null || binding.Moved)
                {
                    var handoff = SessionHandoff.ForFolder(folder, client);
                    var protectedRoot = await ProtectedRootAsync(context.Cwd, root, cancel);
                    var opened = await handoff.OpenNativeJoinAsync(binding, forwarder, cancel, context.DisplayTitle, Preflight(openingHint).GetProperty("nativePreflight"), protectedRoot);
                    if (!opened.Completed) throw new Refused(opened.Code);
                    handle = binding.CurrentHandle ?? throw new Refused("native_handle_unverified");
                }
                if (handle.Client != client || handle.Chat != client || handle.Unmapped) throw new Refused("native_handle_conflict");
                // Generation changes are observed while the same cross-process lease still excludes a stale completion.
                if (options.SignalR && (!hints.TryGetValue(binding.BindingKey, out var prior) || prior.Session != handle.SessionId))
                {
                    if (prior.Keeper is not null) await prior.Keeper.DisposeAsync();
                    var hint = new SessionHints(options);
                    hints[binding.BindingKey] = (handle.SessionId, hint);
                    await hint.ObserveSessionAsync(JsonSerializer.SerializeToElement(new { repositoryId = handle.RepositoryId }),
                        new(true, "Ok", JsonSerializer.SerializeToElement(new { sessionId = handle.SessionId, sessionToken = handle.SessionToken })), cancel);
                }
                var request = invocation is null ? null : await BindInvocationAsync(binding, handle, invocation, cancel);
                File.Delete(path);
                return (handle, request);
            }
            catch (Refused error) when (Transient(error.Code))
            {
                if (!retry) throw;
            }
            catch (Refused) { File.Delete(path); throw; }
            await Task.Delay(delay, cancel);
            delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 4000));
        }
    }

    // Eligibility only: a refused or stalled proof means this join gets no protected scope, never that the join fails.
    private async Task<string?> ProtectedRootAsync(string cwd, string root, CancellationToken ct)
    {
        try { return await Task.Run(() => RootProof(cwd, root), ct).WaitAsync(TimeSpan.FromSeconds(3), ct); }
        catch (TimeoutException) { return null; }
    }

    // Reserve before forwarding. A lost reply stays on its original session, even after process restart.
    private static async Task<string> BindInvocationAsync(NativeJoinBinding binding, SessionHandle handle, Invocation invocation, CancellationToken ct)
    {
        var now = TimeProvider.System.GetUtcNow().ToUnixTimeSeconds();
        if (await NativeJoinHook.BindReadInvocationAsync(binding, invocation.Tool, invocation.Id, invocation.Args, now + 120, now, admit: false, ct: ct) is { } refusal)
            throw new Refused(refusal);
        var result = MutationFence(binding, handle, invocation.Id, invocation.Tool, invocation.Args, reserve: true);
        invocation.LegacyWire = result.Legacy;
        return result.Request;
    }

    // The signed endpoint checks both domains and reserves mutations under its already-authenticated
    // lease, before any registration/status traffic. A rejected read never poisons a legacy retry.
    internal static async Task<string?> AdmitStampedInvocationAsync(NativeJoinBinding binding, string tool, string id, JsonElement args, long expires, long now,
        CancellationToken ct, Func<string, byte[], CancellationToken, Task>? writeReadCache = null, Func<TimeSpan, CancellationToken, Task>? retryDelay = null)
    {
        try
        {
            if (!RelayToolCatalog.TryGet(tool, out var definition) || binding.CurrentHandle is not { } handle) return "native_invocation_invalid";
            _ = MutationFence(binding, handle, id, tool, args, reserve: false);
            if (await NativeJoinHook.BindReadInvocationAsync(binding, tool, id, args, expires, now, admit: !definition.IsMutation, ct: ct,
                writeReadCache: writeReadCache, retryDelay: retryDelay) is { } refusal) return refusal;
            if (definition.IsMutation) _ = MutationFence(binding, handle, id, tool, args, reserve: true);
            return null;
        }
        catch (Refused error) { return error.Code; }
    }

    private static string FenceDirectory(NativeJoinBinding binding) => binding.CallsDirectory;

    private static string FencePath(NativeJoinBinding binding, string id) => Path.Combine(FenceDirectory(binding), NativeCheckout.Hash(binding.BindingKey + ":" + id) + ".json");

    private const int FenceCapacity = 4096;

    // A fence only guards an invocation id against replay. Long past any retry window it is dead weight, and without a sweep a long-lived binding
    // reaches the capacity and refuses every mutation. Runs only when the folder is full; deletes only fence-shaped private files (64 or 67 bytes).
    private static readonly TimeSpan FenceRetention = TimeSpan.FromDays(7);

    private static int SweepExpiredFences(string directory)
    {
        var cutoff = DateTime.UtcNow - FenceRetention;
        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(directory, "*.json").ToList())
        {
            try
            {
                var info = new FileInfo(file);
                if (info.LastWriteTimeUtc >= cutoff || info.Length is not (64 or 67) || !NodeState.IsPrivateFile(file)) continue;
                info.Delete();
                removed++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return removed;
    }

    private static (string Request, bool Legacy) MutationFence(NativeJoinBinding binding, SessionHandle handle, string id, string tool, JsonElement args, bool reserve)
    {
        var directory = FenceDirectory(binding);
        SafeDirectory(directory, false);
        var request = NativeCheckout.Hash(binding.BindingKey + ":" + id);
        var path = FencePath(binding, id);
        var canonical = NativeCheckout.Hash(JsonSerializer.Serialize(new[] { binding.Generation, handle.SessionId, tool, NativeJoinHook.Canonical(args) }));
        if (File.Exists(path))
        {
            if (!NodeState.IsPrivateFile(path) || new FileInfo(path).Length is not (64 or 67)) throw new Refused("native_invocation_conflict");
            var prior = File.ReadAllText(path);
            if (prior.Length == 64)
            {
                var legacy = NativeCheckout.Hash(JsonSerializer.Serialize(new[] { binding.Generation, handle.SessionId, tool, args.GetRawText() }));
                if (prior == legacy) return (request, true);
                // The inactive hook checkpoint also wrote unversioned canonical digests. Preserve
                // their canonical wire, without changing or deleting either kind of old evidence.
                if (prior == canonical) return (request, false);
            }
            else if (prior == "v2:" + canonical) return (request, false);
            throw new Refused("native_invocation_conflict");
        }
        if (reserve)
        {
            SafeDirectory(directory, true);
            if (Directory.EnumerateFiles(directory, "*.json").Take(FenceCapacity).Count() == FenceCapacity
                && (SweepExpiredFences(directory) == 0 || Directory.EnumerateFiles(directory, "*.json").Take(FenceCapacity).Count() == FenceCapacity))
                throw new Refused("native_invocation_capacity");
            NodeState.WritePrivately(path, System.Text.Encoding.ASCII.GetBytes("v2:" + canonical));
        }
        return (request, false);
    }

    /// <summary>
    /// Gives back the fence of a claim renewal the lifecycle has moved past, so continuous renewal holds one slot per dirty file. Only claim_renew, and only a private file matching this
    /// binding generation, session and these arguments. No hub traffic. True when nothing is left to do: the file has gone, or it isn't this renewal's and must stay, which retrying can't change. False leaves the file and means ask again.
    /// </summary>
    internal Task<bool> RetireRenewalFenceAsync(NativeHookContext context, string repositoryId, string expectedGeneration, string invocation, JsonElement args, CancellationToken ct) =>
        RetireClaimFenceAsync(context, repositoryId, expectedGeneration, invocation, RelayTools.ClaimRenew, args, ct);

    /// <summary>Only the lifecycle calls this after its durable retirement proof. A missing or mismatched fence is done; an unavailable exact fence stays owed.</summary>
    internal async Task<bool> RetireClaimFenceAsync(NativeHookContext context, string repositoryId, string expectedGeneration, string invocation, string tool, JsonElement args, CancellationToken ct)
    {
        if (tool is not (RelayTools.ClaimAcquire or RelayTools.ClaimRenew or RelayTools.ClaimRelease)) return false;
        try
        {
            await using var binding = await NativeJoinBinding.AcquireAsync(folder, context.Provider, context.NativeId, Environment.MachineName, repositoryId, context.Cwd, ct, existingOnly: true);
            // A ledger is partitioned by generation, so one from an older generation has no further use for this binding's fences.
            if (binding.Generation != expectedGeneration) return true;
            if (binding.CurrentHandle is not { } handle) return false;
            _ = MutationFence(binding, handle, invocation, tool, args, reserve: false);
            File.Delete(FencePath(binding, invocation));
            return true;
        }
        catch (Refused error) { return error.Code == "native_invocation_conflict"; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException) { return false; }
    }

    internal async Task<NativeEditClaims> EditClaimsAsync(NativeHookContext context, CancellationToken ct)
    {
        var (handle, _) = await EnsureBoundAsync(context, null, ct);
        await using var binding = await NativeJoinBinding.AcquireAsync(folder, context.Provider, context.NativeId,
            Environment.MachineName, handle.RepositoryId, context.Cwd, ct, existingOnly: true);
        if (binding.CurrentHandle?.SessionId != handle.SessionId || !forwarder.MatchesNativeBinding(binding))
            throw new IOException("The native edit binding changed.");
        return new NativeEditClaims(binding.Folder, ProtectedCheckoutRoot.Prove(context.Cwd), handle.RepositoryId,
            handle.SessionId, binding.Generation, this, context);
    }

    internal async Task<AdapterReply> CallAsync(NativeHookContext context, string invocation, string tool, JsonElement args, CancellationToken ct, string? expectedGeneration = null)
    {
        if (invocation is not { Length: > 0 and <= 256 } || invocation.Any(char.IsControl) || args.ValueKind != JsonValueKind.Object ||
            !RelayToolCatalog.TryGet(tool, out var definition) || tool is RelayTools.SessionOpen or RelayTools.SessionBind) return new(false, "native_invocation_invalid");
        if (args.TryGetProperty("sessionToken", out _) || args.TryGetProperty("sessionId", out _) || args.TryGetProperty("_cocernNative", out _) || ProtectedCheckoutRoot.NamedIn(args))
            return new(false, "native_invocation_conflict");
        var cleaned = JsonNode.Parse(args.GetRawText())!.AsObject();
        cleaned.Remove("actingSessionId");
        cleaned.Remove("actingSessionToken");
        args = JsonSerializer.SerializeToElement(cleaned);
        try
        {
            // A scoped confirmation is a fresh read, despite sharing the acquire wire tool; never persist/replay it as a mutation.
            var fileCheck = tool == RelayTools.ClaimAcquire && args.TryGetProperty("confirmGeneration", out _);
            var admission = definition.IsMutation && !fileCheck ? new Invocation(invocation, tool, args) : null;
            var (handle, request) = await EnsureBoundAsync(context, admission, ct, expectedGeneration: expectedGeneration);
            var payload = JsonNode.Parse(admission?.LegacyWire == true ? args.GetRawText() : NativeJoinHook.Canonical(args))!.AsObject();
            if (payload.ContainsKey("repositoryId") && (string?)payload["repositoryId"] != handle.RepositoryId) return new(false, "native_repository_conflict");
            payload["repositoryId"] = handle.RepositoryId;
            // doc_search and doc_section alone may read another repository's docs, named in repository; nothing else leaves the bound one.
            // repositoryId stays the bound repository and repository goes to the hub as given: the hub verifies the acting proof in the bound
            // repository and applies this session's tool profile, then authorizes the read by this node's credential and its repositories.
            // A malformed value also stays for the hub to refuse, never read silently as the bound repository.
            if (definition.RequiresSession || tool == RelayTools.GetStatus)
            { payload["sessionId"] = handle.SessionId; payload["sessionToken"] = handle.SessionToken; }
            payload["actingSessionId"] = handle.SessionId; payload["actingSessionToken"] = handle.SessionToken;
            if (definition.IsMutation && request is not null) payload["requestId"] = request;
            if (fileCheck) payload["requestId"] = invocation;
            var arguments = RelayForwarder.WithOrigin(JsonSerializer.SerializeToElement(payload), background: false);
            if (tool == RelayTools.ControlRequest) arguments = CoordinationTools.WithOwnSession(arguments, handle.SessionId);
            var reply = tool == RelayTools.CheckInbox ? await InboxWait.CheckAsync(modelCalls, arguments, InboxWait.PollInterval, ct,
                hints.Values.FirstOrDefault(entry => entry.Session == handle.SessionId).Keeper ?? inboxWaitHints) :
                await ConditionalRead.ForwardAsync(modelCalls, tool, arguments, ct);
            if (reply.Ok && tool == RelayTools.SessionLabelSet)
                await RecordLabelAsync(context, handle, reply, expectedGeneration, ct);
            if (reply.Ok && options.SignalR && tool == RelayTools.CheckInbox)
                foreach (var entry in hints.Values.Where(entry => entry.Session == handle.SessionId)) entry.Keeper.ResetHint();
            return reply;
        }
        catch (Refused error) { return new(false, error.Code); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(false, "native_join_pending"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException)
        { return new(false, "native_private_checkout_required"); }
    }

    private void RefreshLabel(NativeJoinBinding binding, AdapterReply reply)
    {
        if (!reply.Ok || !forwarder.MatchesNativeBinding(binding) || binding.CurrentHandle is not { } own ||
            reply.Data is not { ValueKind: JsonValueKind.Object } data || ChatLocators.Text(data, "label") is not { Length: > 0 } label ||
            !data.TryGetProperty("bindingVersion", out var version) || !version.TryGetInt64(out var bindingVersion)) return;
        SessionHandoff.ForFolder(folder, new(binding.Provider, binding.NativeId)).Rename(JsonSerializer.SerializeToElement(new
        { repositoryId = own.RepositoryId, sessionId = own.SessionId, sessionToken = own.SessionToken, label }), bindingVersion);
    }

    private async Task RecordLabelAsync(NativeHookContext context, SessionHandle expected, AdapterReply reply, string? generation, CancellationToken ct)
    {
        try
        {
            await using var binding = await NativeJoinBinding.AcquireAsync(folder, context.Provider, context.NativeId,
                Environment.MachineName, expected.RepositoryId, context.Cwd, ct, existingOnly: true);
            if ((generation is null || binding.Generation == generation) && binding.CurrentHandle is { } own &&
                own.SessionId == expected.SessionId && own.SessionToken == expected.SessionToken) RefreshLabel(binding, reply);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or OperationCanceledException)
        { /* The successful hub mutation stands; the next authenticated probe repairs this private display cache. */ }
    }

    // Discovery/background startup must never turn a pending hook intent into a session.
    // The next genuine CoCern PreToolUse owns recovery, under its normal bounded deadline.
    internal Task ResumeAsync(CancellationToken ct) => Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync();
        foreach (var entry in hints.Values) await entry.Keeper.DisposeAsync();
        await inboxWaitHints.DisposeAsync();
        stopping.Dispose();
    }
}
