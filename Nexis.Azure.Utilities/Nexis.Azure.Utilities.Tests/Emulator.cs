using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Sas;

namespace Nexis.Azure.Utilities.Tests;

/// <summary>A test on the storage emulator: skipped unless AZURITE_MAIN names dist/src/blob/main.js of our Azurite (ref12labs/azurite).</summary>
public sealed class EmulatorFactAttribute : FactAttribute
{
    public EmulatorFactAttribute()
    {
        if (!File.Exists(Environment.GetEnvironmentVariable("AZURITE_MAIN"))) Skip = "AZURITE_MAIN is not set";
    }
}

/// <summary>One emulator on 127.0.0.1 for a test class, on a free port, with a clock that can be moved ahead. No real storage is ever used.</summary>
public sealed class Emulator : IDisposable
{
    private const string Account = "devstoreaccount1";
    // The emulator's published test key
    private const string Key = "Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==";

    private readonly Process? process;
    private readonly string dir = Path.Combine(Path.GetTempPath(), "nexutils-azurite-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly int port;

    public Emulator()
    {
        var main = Environment.GetEnvironmentVariable("AZURITE_MAIN");
        if (!File.Exists(main)) return;
        var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        Directory.CreateDirectory(Path.Combine(dir, "data"));
        SetClockAhead(TimeSpan.Zero);
        var start = new ProcessStartInfo("node", [main, "--blobHost", "127.0.0.1", "--blobPort", port.ToString(), "--location", Path.Combine(dir, "data"), "--skipApiVersionCheck", "--debug", DebugLog])
        {
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.Environment["AZURITE_CLOCK_OFFSET_FILE"] = Path.Combine(dir, "clock-offset");
        process = Process.Start(start)!;
        process.OutputDataReceived += (_, _) => { }; process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine(); process.BeginErrorReadLine();
        for (var i = 0; i < 150; i++)
        {
            try { using var probe = new TcpClient(); probe.Connect("127.0.0.1", port); return; } catch (SocketException) { Thread.Sleep(100); }
        }

        throw new InvalidOperationException("Azurite did not start");
    }

    public string DebugLog => Path.Combine(dir, "debug.log");

    public void SetClockAhead(TimeSpan ahead) => File.WriteAllText(Path.Combine(dir, "clock-offset"), ((long)ahead.TotalSeconds).ToString());

    /// <summary>A new container, addressed with a SAS as the live jobs do.</summary>
    public (BlobContainerClient Container, Uri Uri) NewContainer()
    {
        var credential = new StorageSharedKeyCredential(Account, Key);
        var container = new BlobContainerClient(new Uri($"http://127.0.0.1:{port}/{Account}/t{Guid.NewGuid():N}"), credential);
        container.Create();
        var sas = new BlobSasBuilder(BlobContainerSasPermissions.All, DateTimeOffset.UtcNow.AddDays(2)) { BlobContainerName = container.Name, Resource = "c", StartsOn = DateTimeOffset.UtcNow.AddMinutes(-5) };
        return (container, new Uri($"{container.Uri}?{sas.ToSasQueryParameters(credential)}"));
    }

    public void Dispose()
    {
        if (process == null) return;
        process.Kill(true); process.WaitForExit();
        Directory.Delete(dir, true);
    }
}
