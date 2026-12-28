import sys
path = "src/Microsoft.TestPlatform.CommunicationUtilities/SocketClient.cs"
text = open(path, encoding="utf-8-sig").read()
old = """        Task.Run(() => _tcpClient.MessageLoopAsync(
                _channel,
                StopOnError,
                _cancellation.Token))
            .ConfigureAwait(false);
"""
new = """        Task.Factory.StartNew(() => _tcpClient.MessageLoopAsync(
                _channel,
                StopOnError,
                _cancellation.Token),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
"""
text = text.replace("\r\n", "\n")
assert text.count(old) == 1
open(path, "w").write(text.replace(old, new))
