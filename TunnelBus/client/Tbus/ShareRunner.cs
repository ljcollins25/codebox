using System.Diagnostics;
using System.Net.Sockets;

namespace Tbus;

/// <summary>
/// Runs shares in the foreground: per share register -> built-in chisel client (ChiselClient) -> watch; reconnect with backoff;
/// re-register when the bus forgot the name (restart) or the connection died; unregister on cancel. Each share has its own
/// connection because every registration has its own chisel user limited to its own port. The Access headers go straight onto the
/// websocket handshake, so no secret leaves this process.
/// </summary>
internal sealed class ShareRunner(Host host, AppConfig config, Credentials creds, Log log, BusClient? bus, ShareMeta? meta = null, string lane = "", IReadOnlyDictionary<string, string>? accessOverride = null, Registration? fixedReg = null)
{
    private string Tag(string name) => lane == "" ? $"[{name}]" : $"[{lane}:{name}]";
    private bool _tokenRefused;
    public static string StopMarker(Host host, string name) => Path.Combine(host.Home, "stop", name);

    public async Task<int> RunAsync(IReadOnlyList<ShareSpec> specs, CancellationToken ct)
    {
        var access = accessOverride ?? creds.AccessHeaders();
        if (access.Count == 0) log.Info("note: no Cloudflare Access credentials (service token or login); the bus will refuse the calls if Access is on.");
        foreach (var s in specs) { try { File.Delete(StopMarker(host, s.Name)); } catch (IOException) { } }

        log.Info($"{(lane==""?"":lane+" ")}bus {config.Bus}; {specs.Count} share(s); {(fixedReg != null ? "per-name credentials, no registration; Ctrl+C to stop" : "Ctrl+C to stop and unregister")}");
        var tasks = specs.Select(s => Task.Run(() => RunShare(s, access, ct))).ToArray();
        try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch (OperationCanceledException) { }

        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        foreach (var s in specs)
        {
            if (bus == null || File.Exists(StopMarker(host, s.Name))) continue; // no registration, nothing to unregister; tbus stop already unregistered it
            try { await bus.UnregisterAsync(s.Name, cleanup.Token).ConfigureAwait(false); log.Info($"{Tag(s.Name)} unregistered"); }
            catch (Exception e) { log.Error($"{Tag(s.Name)} could not unregister: {e.Message}"); }
        }
        foreach (var s in specs) { try { File.Delete(StopMarker(host, s.Name)); } catch (IOException) { } }
        return _tokenRefused ? 2 : 0;
    }

    private async Task RunShare(ShareSpec s, IReadOnlyDictionary<string, string> access, CancellationToken ct)
    {
        var backoff = host.BackoffStart;
        var tag = Tag(s.Name);
        await WarnIfUnreachable(s, ct).ConfigureAwait(false);
        while (!ct.IsCancellationRequested)
        {
            var startedAt = DateTime.UtcNow;
            try
            {
                Registration reg;
                if (fixedReg != null) { reg = fixedReg; log.Info($"{tag} connecting (per-name credentials; not registering)"); }
                else
                {
                    log.Info($"{tag} registering");
                    reg = await bus!.RegisterAsync(s.Name, ct, meta).ConfigureAwait(false);
                    log.Info($"{tag} registered (bus port {reg.Port}); connecting");
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(1000, host.PollInterval.TotalMilliseconds)), ct).ConfigureAwait(false); // the server reloads its authfile
                }
                var stopped = await RunConnection(s, reg, access, ct).ConfigureAwait(false);
                if (stopped) return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e) when (e is BusException or HttpRequestException or TaskCanceledException or IOException or ChiselRefusedException or PipeAuthException or System.Net.WebSockets.WebSocketException or System.Net.Sockets.SocketException)
            {
                log.Error($"{tag} {e.Message}");
            }
            if (DateTime.UtcNow - startedAt > TimeSpan.FromSeconds(30)) backoff = host.BackoffStart;
            log.Info($"{tag} retrying in {backoff.TotalSeconds:0.#}s");
            try { await Task.Delay(backoff, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, host.BackoffMax.Ticks));
        }
    }

    /// <summary>Runs one chisel connection until it drops, the bus forgets the name, or tbus stop/Ctrl+C. True = do not run again.</summary>
    private async Task<bool> RunConnection(ShareSpec s, Registration reg, IReadOnlyDictionary<string, string> access, CancellationToken ct)
    {
        var tag = Tag(s.Name);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (reg.Token != null) return await RunPipeConnection(s, reg, run, ct).ConfigureAwait(false);
        var options = new ChiselOptions
        {
            Server = ChiselClient.WebSocketUrl(config.Bus),
            Headers = access,
            User = reg.User, Password = reg.Password,
            Remotes = [new ChiselRemote(reg.Port, s.TargetHost, s.TargetPort)],
            KeepAlive = host.KeepAlive,
            Log = m => log.Info($"{tag} {m}"),
            OnConnected = () => log.Info($"{tag} connected: {config.PublicUrl(s.Name)} -> {s.Target}"),
        };
        var conn = Task.Run(() => ChiselClient.RunAsync(options, run.Token), CancellationToken.None);
        var stopped = false;
        try
        {
            var lastCheck = DateTime.UtcNow;
            var tick = TimeSpan.FromMilliseconds(Math.Min(1000, host.PollInterval.TotalMilliseconds));
            while (true)
            {
                var done = await Task.WhenAny(conn, Task.Delay(tick, ct)).ConfigureAwait(false);
                if (ct.IsCancellationRequested) { stopped = true; return true; }
                if (done == conn) { await conn.ConfigureAwait(false); log.Info($"{tag} connection closed"); return false; }
                if (File.Exists(StopMarker(host, s.Name))) { log.Info($"{tag} stopped by 'tbus stop'"); stopped = true; return true; }
                if (bus == null || DateTime.UtcNow - lastCheck < host.PollInterval) continue; // no registry polling without an admin token
                lastCheck = DateTime.UtcNow;
                try
                {
                    var rows = await bus.ListAsync(ct).ConfigureAwait(false);
                    if (rows.All(r => r.Name != s.Name)) { log.Info($"{tag} the bus no longer knows this name (restart?); re-registering"); return false; }
                }
                catch (Exception e) when (e is BusException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
                {
                    log.Info($"{tag} bus not reachable ({e.Message}); the connection stays up");
                }
            }
        }
        finally
        {
            run.Cancel();
            try { await conn.ConfigureAwait(false); } catch (Exception) when (stopped || !conn.IsCompletedSuccessfully) { /* surfaced by the loop above when it matters */ }
        }
    }

    /// <summary>Pipe bus: one WebSocket to the name's Durable Object with this name's own token. No Access headers go to it.</summary>
    private async Task<bool> RunPipeConnection(ShareSpec s, Registration reg, CancellationTokenSource run, CancellationToken ct)
    {
        var tag = Tag(s.Name);
        var provider = new PipeProvider(config.ProviderSocketUrl(reg.SocketPath ?? "/_bus/ws/" + s.Name), reg.Token!, s.TargetHost, s.TargetPort, m => log.Info($"{tag} {m}"));
        var conn = Task.Run(() => provider.RunOnceAsync(() => log.Info($"{tag} connected: {config.PublicUrl(s.Name)} -> {s.Target}"), run.Token), CancellationToken.None);
        try
        {
            var lastCheck = DateTime.UtcNow;
            var tick = TimeSpan.FromMilliseconds(Math.Min(1000, host.PollInterval.TotalMilliseconds));
            while (true)
            {
                var done = await Task.WhenAny(conn, Task.Delay(tick, ct)).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return true;
                if (done == conn)
                {
                    try { await conn.ConfigureAwait(false); log.Info($"{tag} connection closed"); }
                    catch (PipeAuthException e) when (fixedReg != null) { log.Error($"{tag} token refused: {e.Message}; not registering again, exiting"); _tokenRefused = true; return true; } // a per-name token cannot register: the holder of the admin credential must hand out a new one
                    catch (PipeAuthException e) { log.Info($"{tag} {e.Message}; registering again"); }
                    return false;
                }
                if (File.Exists(StopMarker(host, s.Name))) { log.Info($"{tag} stopped by 'tbus stop'"); return true; }
                if (bus == null || DateTime.UtcNow - lastCheck < host.PollInterval) continue; // no registry polling without an admin token
                lastCheck = DateTime.UtcNow;
                try
                {
                    var rows = await bus.ListAsync(ct).ConfigureAwait(false);
                    if (rows.All(r => r.Name != s.Name)) { log.Info($"{tag} the bus no longer knows this name; re-registering"); return false; }
                }
                catch (Exception e) when (e is BusException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested) { }
            }
        }
        finally { run.Cancel(); try { await conn.ConfigureAwait(false); } catch (Exception) { } }
    }

    private async Task WarnIfUnreachable(ShareSpec s, CancellationToken ct)
    {
        try
        {
            using var c = new TcpClient();
            using var t = CancellationTokenSource.CreateLinkedTokenSource(ct); t.CancelAfter(2000);
            await c.ConnectAsync(s.TargetHost, s.TargetPort, t.Token).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            log.Info($"{Tag(s.Name)} warning: nothing answers on {s.Target} from this machine yet (sharing anyway)");
        }
    }
}
