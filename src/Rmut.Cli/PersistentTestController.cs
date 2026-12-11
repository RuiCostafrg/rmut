using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace Rmut.Cli;

// The editor protocol used by the TranslationLayer bundled with SDK 10.0.404.
// A console connection survives individual runs. No test session is requested,
// so VSTest starts and releases a separate testhost for every request.
internal sealed class PersistentTestController(string console, IReadOnlyDictionary<string, string> environment,
    string workingDirectory)
    : IAsyncDisposable
{
    private Process? process;
    private NetworkStream? stream;
    private bool disabled;
    private int version;

    internal async Task<ProcessResult> RunAsync(string assembly, string results,
        KeyValuePair<string, string> selection, TimeSpan timeout, CancellationToken cancellation)
    {
        if (disabled)
            return new ProcessResult(-1, "", "The VSTest controller is unavailable.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        try
        {
            if (stream is null)
                await ConnectAsync(token);
            var settings = new XElement("RunSettings",
                new XElement("RunConfiguration",
                    new XElement("ResultsDirectory", results),
                    new XElement("TargetFrameworkVersion", ".NETCoreApp,Version=v10.0"),
                    new XElement("DotNetHostPath", Path.Combine(environment["VSTEST_DOTNET_ROOT_PATH"], "dotnet")),
                    new XElement("EnvironmentVariables", new XElement(selection.Key, selection.Value))),
                new XElement("LoggerRunSettings", new XElement("Loggers", new XElement("Logger",
                    new XAttribute("friendlyName", "trx"), new XAttribute("enabled", "true"),
                    new XElement("Configuration", new XElement("LogFilePrefix", "rm"))))));
            await SendAsync("TestExecution.RunAllWithDefaultHost",
                new { Sources = new[] { assembly }, RunSettings = settings.ToString() }, token, version);

            var output = new StringBuilder();
            while (true)
            {
                using var message = await ReceiveAsync(token);
                switch (message.RootElement.GetProperty("MessageType").GetString())
                {
                    case "TestExecution.StatsChange":
                        break;
                    case "TestSession.Message":
                        output.AppendLine(message.RootElement.GetProperty("Payload").GetProperty("Message").GetString());
                        break;
                    case "TestExecution.Completed":
                        var complete = message.RootElement.GetProperty("Payload").GetProperty("TestRunCompleteArgs");
                        if (complete.GetProperty("IsAborted").GetBoolean() ||
                            complete.GetProperty("IsCanceled").GetBoolean() ||
                            complete.TryGetProperty("Error", out var error) && error.ValueKind != JsonValueKind.Null)
                            throw new IOException($"VSTest reported an incomplete run. {output}");
                        var stats = complete.GetProperty("TestRunStatistics").GetProperty("Stats");
                        var failed = stats.TryGetProperty("Failed", out var count) && count.GetInt32() > 0;
                        return new ProcessResult(failed ? 1 : 0, output.ToString(), "");
                    default:
                        throw new IOException("Unexpected VSTest editor protocol message.");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or Win32Exception or JsonException or
            InvalidOperationException or KeyNotFoundException or FormatException or OperationCanceledException)
        {
            await StopAsync();
            cancellation.ThrowIfCancellationRequested();
            return new ProcessResult(-1, "", ex.Message, deadline.IsCancellationRequested);
        }
    }

    private async Task ConnectAsync(CancellationToken cancellation)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(environment["VSTEST_DOTNET_ROOT_PATH"], "dotnet"),
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add(console);
        start.ArgumentList.Add($"/parentprocessid:{Environment.ProcessId}");
        start.ArgumentList.Add($"/port:{((IPEndPoint)listener.LocalEndpoint).Port}");
        foreach (var (name, value) in environment)
            start.Environment[name] = value;
        process = Process.Start(start) ?? throw new IOException("Could not start the VSTest controller.");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        connect.CancelAfter(TimeSpan.FromSeconds(5));
        var pending = listener.AcceptSocketAsync(connect.Token).AsTask();
        var exited = process.WaitForExitAsync(connect.Token);
        if (await Task.WhenAny(pending, exited) == exited && !pending.IsCompletedSuccessfully)
        {
            await connect.CancelAsync();
            try { (await pending).Dispose(); }
            catch (OperationCanceledException) { }
            throw new IOException("VSTest controller exited before connecting.");
        }
        var socket = await pending;
        socket.NoDelay = true;
        stream = new NetworkStream(socket, ownsSocket: true);
        using var greeting = await ReceiveAsync(connect.Token);
        if (greeting.RootElement.GetProperty("MessageType").GetString() != "TestSession.Connected")
            throw new IOException("VSTest controller did not send its greeting.");
        await SendAsync("ProtocolVersion", 7, connect.Token);
        using var response = await ReceiveAsync(connect.Token);
        if (response.RootElement.GetProperty("MessageType").GetString() != "ProtocolVersion" ||
            (version = response.RootElement.GetProperty("Payload").GetInt32()) != 7)
            throw new IOException("Unsupported VSTest editor protocol version.");
    }

    private async Task SendAsync(string messageType, object? payload, CancellationToken cancellation, int? version = null)
    {
        var message = version is { } number
            ? JsonSerializer.Serialize(new { Version = number, MessageType = messageType, Payload = payload })
            : JsonSerializer.Serialize(new { MessageType = messageType, Payload = payload });
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        writer.Write(message);
        await stream!.WriteAsync(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), cancellation);
    }

    private async Task<JsonDocument> ReceiveAsync(CancellationToken cancellation)
    {
        // VSTest frames JSON with BinaryWriter.Write(string), whose length prefix
        // is the UTF-8 byte count encoded in seven-bit groups.
        var prefix = new byte[1];
        var length = 0;
        for (var shift = 0; shift <= 21; shift += 7)
        {
            await stream!.ReadExactlyAsync(prefix, cancellation);
            length |= (prefix[0] & 127) << shift;
            if (prefix[0] >= 128)
                continue;
            var bytes = new byte[length];
            await stream.ReadExactlyAsync(bytes, cancellation);
            return JsonDocument.Parse(bytes);
        }
        throw new IOException("Invalid VSTest message length.");
    }

    public async ValueTask DisposeAsync()
    {
        if (stream is not null && process is { HasExited: false })
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try
            {
                await SendAsync("TestSession.Terminate", null, deadline.Token);
                await process.WaitForExitAsync(deadline.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
            }
        }
        await StopAsync();
    }

    private async Task StopAsync()
    {
        disabled = true;
        stream?.Dispose();
        stream = null;
        if (process is null)
            return;
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when ((ex is InvalidOperationException or Win32Exception) && process.HasExited)
        {
        }
        await process.WaitForExitAsync();
        process.Dispose();
        process = null;
    }
}
