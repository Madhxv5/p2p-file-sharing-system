using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace OfflineP2PShare;

public sealed class TransferService
{
    private const int TcpPort = 5000;
    private const int UdpPort = 5001;
    private const int BufferSize = 8 * 1024 * 1024; // Preserved 8 MiB buffer.
    public static readonly string ReceiveFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "P2PReceivedFiles");
    private readonly CancellationTokenSource _shutdown = new();
    private TcpListener? _listener;

    public event Action<string>? StatusChanged;
    public event Action<TransferProgress>? ProgressChanged;
    public event Action<PeerInfo>? PeerDiscovered;
    public event Action<IncomingFileRequest>? IncomingFileRequested;

    public async Task StartAsync()
    {
        Directory.CreateDirectory(ReceiveFolder);
        _listener = new TcpListener(IPAddress.Any, TcpPort);
        _listener.Start();
        _ = Task.Run(() => AcceptLoopAsync(_shutdown.Token));
        _ = Task.Run(() => DiscoveryResponderAsync(_shutdown.Token));
        StatusChanged?.Invoke($"Listening on TCP {TcpPort}");
        await Task.CompletedTask;
    }

    public void Stop()
    {
        if (!_shutdown.IsCancellationRequested) _shutdown.Cancel();
        try { _listener?.Stop(); } catch { }
    }

    public async Task DiscoverAsync(TimeSpan duration)
    {
        using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        var endpoint = new IPEndPoint(IPAddress.Broadcast, UdpPort);
        var data = Encoding.UTF8.GetBytes("P2P_DISCOVER_V1");
        var end = DateTime.UtcNow + duration;
        StatusChanged?.Invoke("Searching for nearby devices…");
        while (DateTime.UtcNow < end)
        {
            await udp.SendAsync(data, data.Length, endpoint);
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
            try
            {
                var result = await udp.ReceiveAsync(cts.Token);
                var parts = Encoding.UTF8.GetString(result.Buffer).Split('|');
                if (parts.Length >= 3 && parts[0] == "P2P_PEER_V1" && !IPAddress.IsLoopback(result.RemoteEndPoint.Address))
                    PeerDiscovered?.Invoke(new PeerInfo { Name = parts[1], Ip = result.RemoteEndPoint.Address.ToString() });
            }
            catch (OperationCanceledException) { }
        }
        StatusChanged?.Invoke("Discovery complete");
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && _listener is not null)
            {
                var client = await _listener.AcceptTcpClientAsync(token);
                _ = Task.Run(() => HandleClientAsync(client, token), token);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { StatusChanged?.Invoke($"Receiver error: {ex.Message}"); }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            string? tempPath = null;
            try
            {
                client.NoDelay = true;
                await using var stream = client.GetStream();
                using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
                using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
                string command = reader.ReadString();
                if (command != "FILE_V1") return;
                string sender = reader.ReadString();
                string incomingName = Path.GetFileName(reader.ReadString());
                long length = reader.ReadInt64();
                string expectedHash = reader.ReadString();
                if (length < 0 || length > 1L * 1024 * 1024 * 1024 * 1024) { writer.Write("REJECT"); writer.Flush(); return; }

                var request = new IncomingFileRequest { SenderName = sender, RemoteAddress = client.Client.RemoteEndPoint?.ToString() ?? "Unknown", FileName = incomingName, Length = length };
                IncomingFileRequested?.Invoke(request);
                bool accepted;
                try { accepted = await request.Decision.Task.WaitAsync(TimeSpan.FromMinutes(2), token); }
                catch (TimeoutException) { accepted = false; }
                if (!accepted) { writer.Write("REJECT"); writer.Flush(); StatusChanged?.Invoke($"Rejected {incomingName}"); return; }

                writer.Write("ACCEPT"); writer.Flush();
                string destination = UniquePath(ReceiveFolder, incomingName);
                tempPath = destination + "." + Guid.NewGuid().ToString("N") + ".part";
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    byte[] buffer = new byte[BufferSize];
                    long remaining = length, received = 0, lastReceived = 0;
                    var overall = Stopwatch.StartNew();
                    var reportTimer = Stopwatch.StartNew();
                    while (remaining > 0)
                    {
                        int wanted = (int)Math.Min(buffer.Length, remaining);
                        int count = await stream.ReadAsync(buffer.AsMemory(0, wanted), token);
                        if (count == 0) throw new EndOfStreamException("Sender disconnected before transfer completed.");
                        await output.WriteAsync(buffer.AsMemory(0, count), token);
                        sha.AppendData(buffer, 0, count);
                        remaining -= count;
                        received += count;
                        if (reportTimer.ElapsedMilliseconds >= 250 || remaining == 0)
                        {
                            double elapsed = Math.Max(0.001, overall.Elapsed.TotalSeconds);
                            ProgressChanged?.Invoke(new TransferProgress("Receiving", received, length, received / elapsed / (1024d * 1024d)));
                            lastReceived = received;
                            reportTimer.Restart();
                        }
                    }
                    await output.FlushAsync(token);
                }

                string actualHash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
                if (!FixedHashEquals(expectedHash, actualHash)) { writer.Write("FAILED"); writer.Flush(); throw new InvalidDataException("SHA-256 verification failed; file discarded."); }
                File.Move(tempPath, destination);
                tempPath = null;
                writer.Write("VERIFIED"); writer.Flush();
                StatusChanged?.Invoke($"Received and verified: {incomingName}");
                ProgressChanged?.Invoke(new TransferProgress("Received", length, length, 0));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { StatusChanged?.Invoke($"Transfer error: {ex.Message}"); }
            finally { if (tempPath is not null && File.Exists(tempPath)) { try { File.Delete(tempPath); } catch { } } }
        }
    }

    public async Task SendFileAsync(string ip, string path)
    {
        path = path.Trim().Trim('"', '\'');
        if (!File.Exists(path)) throw new FileNotFoundException("Selected file was not found.", path);
        var info = new FileInfo(path);
        StatusChanged?.Invoke("Calculating SHA-256…");
        string hash;
        await using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
        using (var sha = SHA256.Create())
            hash = Convert.ToHexString(await sha.ComputeHashAsync(input, _shutdown.Token)).ToLowerInvariant();

        using var client = new TcpClient { NoDelay = true };
        StatusChanged?.Invoke($"Connecting to {ip}:{TcpPort}…");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await client.ConnectAsync(IPAddress.Parse(ip), TcpPort, timeout.Token);
        await using var stream = client.GetStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write("FILE_V1"); writer.Write(Environment.MachineName); writer.Write(info.Name); writer.Write(info.Length); writer.Write(hash); writer.Flush();
        StatusChanged?.Invoke("Waiting for receiver to accept…");
        string response = reader.ReadString();
        if (response != "ACCEPT") throw new IOException("Receiver rejected the file or returned an invalid response.");

        StatusChanged?.Invoke("Sending file…");
        await using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            byte[] buffer = new byte[BufferSize];
            long sent = 0;
            var overall = Stopwatch.StartNew();
            var lastReport = Stopwatch.StartNew();
            while (true)
            {
                int count = await input.ReadAsync(buffer.AsMemory(), _shutdown.Token);
                if (count == 0) break;
                await stream.WriteAsync(buffer.AsMemory(0, count), _shutdown.Token);
                sent += count;
                if (lastReport.ElapsedMilliseconds >= 250 || sent == info.Length)
                {
                    ProgressChanged?.Invoke(new TransferProgress("Sending", sent, info.Length, sent / Math.Max(0.001, overall.Elapsed.TotalSeconds) / (1024d * 1024d)));
                    lastReport.Restart();
                }
            }
            await stream.FlushAsync(_shutdown.Token);
        }
        string final = reader.ReadString();
        if (final != "VERIFIED") throw new IOException($"Receiver could not verify the file: {final}");
        ProgressChanged?.Invoke(new TransferProgress("Sent and verified", info.Length, info.Length, 0));
        StatusChanged?.Invoke($"Transfer complete: {info.Name}");
    }

    private async Task DiscoveryResponderAsync(CancellationToken token)
    {
        try
        {
            using var udp = new UdpClient(UdpPort) { EnableBroadcast = true };
            while (!token.IsCancellationRequested)
            {
                var result = await udp.ReceiveAsync(token);
                if (Encoding.UTF8.GetString(result.Buffer) == "P2P_DISCOVER_V1")
                {
                    byte[] bytes = Encoding.UTF8.GetBytes($"P2P_PEER_V1|{Environment.MachineName}|{TcpPort}");
                    await udp.SendAsync(bytes, result.RemoteEndPoint, token);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { StatusChanged?.Invoke($"UDP discovery unavailable: {ex.Message}"); }
    }

    private static bool FixedHashEquals(string expected, string actual)
    {
        try { return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expected), Convert.FromHexString(actual)); }
        catch (FormatException) { return false; }
    }

    private static string UniquePath(string folder, string name)
    {
        name = Path.GetFileName(name);
        string path = Path.Combine(folder, name);
        if (!File.Exists(path)) return path;
        string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
        for (int i = 1; ; i++) { path = Path.Combine(folder, $"{stem} ({i}){ext}"); if (!File.Exists(path)) return path; }
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double n = bytes; int i = 0;
        while (n >= 1024 && i < units.Length - 1) { n /= 1024; i++; }
        return $"{n:0.##} {units[i]}";
    }
}

public sealed class IncomingFileRequest
{
    public string SenderName { get; init; } = "";
    public string RemoteAddress { get; init; } = "";
    public string FileName { get; init; } = "";
    public long Length { get; init; }
    public TaskCompletionSource<bool> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public sealed record TransferProgress(string Direction, long Bytes, long Total, double MegabytesPerSecond)
{
    public double Percent => Total <= 0 ? 100 : Math.Clamp(Bytes * 100d / Total, 0, 100);
}
