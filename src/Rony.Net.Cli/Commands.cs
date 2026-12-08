using Rony.Handlers;
using Rony.Interfaces;
using Rony.Listeners;
using Rony.Models;
using Rony.Net;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Rony.Cli
{
    /// <summary>The five commands.</summary>
    internal static class Commands
    {
        private static readonly HashSet<string> NoValues = new HashSet<string>();
        private const int MaxBufferedBytes = 16 * 1024 * 1024;
        private static readonly string[] FramingValues = { "delimiter", "length-prefix" };

        public static async Task<int> RunAsync(string[] args, Sink sink, CancellationToken stop)
        {
            var line = CommandLine.Parse(args, new HashSet<string> { "port", "address", "journal", "keep", "control", "control-address" }, new HashSet<string> { "quiet", "watch" });
            var path = line.SinglePositional("the configuration file");
            var keep = line.Keep();
            var control = line.Control();
            var controlAddress = line.ControlAddress();
            var overrides = new ConfigurationOverrides();
            if (line.Has("port", out _)) overrides.Port = line.Port();
            if (line.Has("address", out _)) overrides.Address = line.Address();

            // Opened first, so an unopenable journal fails before anything is loaded or bound.
            var journal = RequestJournalFile.Open(line, sink);
            try
            {
                return await ServeAsync(line, path, keep, control, controlAddress, overrides, journal, sink, stop).ConfigureAwait(false);
            }
            catch
            {
                journal?.Abandon();
                throw;
            }
            finally
            {
                journal?.Dispose();
            }
        }

        private static async Task<int> ServeAsync(CommandLine line, string path, int keep, int? control, IPAddress controlAddress, ConfigurationOverrides overrides,
            RequestJournalFile journal, Sink sink, CancellationToken stop)
        {
            // Read before loading, so an edit made right after the start is noticed.
            var baseline = line.Has("watch") ? ConfigWatcher.TryRead(path) : null;
            using (var set = Load(path, overrides))
            {
                var servers = set.Servers;
                set.Mock.MaxReceivedRequests = keep;
                foreach (var server in servers)
                {
                    server.MaxConnectionRecords = keep;
                    if (journal != null) server.RequestReceived += journal.Write;
                    // Attached before the server can accept a connection, so a client reacting to the line below loses no log line.
                    // With several servers every line starts with the transport and port, to tell them apart.
                    if (!line.Has("quiet"))
                    {
                        var current = server;
                        server.Log = text => LogUnlessListening(sink, servers.Count > 1 ? $"{(current.Listener is UnixSocketServer socket ? "unix " + socket.Path : Transport(current) + ":" + current.Port)} {text}" : text);
                    }
                }

                // Created (and subscribed to the servers) before they start, so no request is missed.
                using (var endpoint = CreateControl(control, controlAddress, servers, keep))
                {
                    // One by one, to know which server failed; the ones already started are stopped again.
                    foreach (var server in servers)
                    {
                        var unix = server.Listener as UnixSocketServer;
                        try
                        {
                            server.Start();
                        }
                        catch (ArgumentOutOfRangeException) when (unix != null)
                        {
                            set.Stop();
                            throw new InputException($"{path}: server.path \"{unix.Path}\" is too long for a Unix socket (the limit is about 104 bytes).");
                        }
                        catch (SocketException exception) when (unix != null && exception.SocketErrorCode == SocketError.AddressAlreadyInUse)
                        {
                            set.Stop();
                            throw new InputException($"{path}: server.path \"{unix.Path}\" is already in use: a file exists at that path.");
                        }
                        catch
                        {
                            set.Stop();
                            throw;
                        }
                    }

                    if (endpoint != null) await endpoint.StartAsync().ConfigureAwait(false);
                    foreach (var server in servers)
                    {
                        sink.WriteLine(server.Listener is UnixSocketServer socket
                            ? "Listening on unix " + socket.Path
                            : $"Listening on {Transport(server)} {Format(server.Address, server.Port)}");
                    }
                    if (endpoint != null) WriteControlLine(sink, endpoint);

                    ConfigWatcher watcher = null;
                    try
                    {
                        if (line.Has("watch"))
                        {
                            watcher = new ConfigWatcher(set, path, baseline, sink);
                            watcher.Start();
                        }

                        await WaitForStopAsync(stop).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (watcher != null)
                        {
                            await watcher.StopAsync().ConfigureAwait(false);
                            watcher.Dispose();
                        }
                    }

                    if (endpoint != null) await endpoint.StopAsync().ConfigureAwait(false);
                    await set.StopAsync().ConfigureAwait(false);
                }
            }

            return 0;
        }

        public static int Validate(string[] args, Sink sink)
        {
            var line = CommandLine.Parse(args, NoValues, NoValues);
            var path = line.SinglePositional("the configuration file");
            try
            {
                MockServer.ValidateFile(path);
            }
            catch (Exception exception) when (IsInputError(exception))
            {
                throw new InputException($"{path}: {exception.Message}");
            }

            sink.WriteLine("OK");
            return 0;
        }

        public static async Task<int> RecordAsync(string[] args, Sink sink, CancellationToken stop)
        {
            var values = new HashSet<string>(FramingValues) { "target", "out", "port", "address" };
            var flags = new HashSet<string> { "tls", "target-tls", "target-insecure", "stx-etx", "force", "quiet" };
            var line = CommandLine.Parse(args, values, flags);
            if (line.Positionals.Count > 0) throw new UsageException($"Unexpected argument: {line.Positionals[0]}.");
            if (!line.Has("target", out var target)) throw new UsageException("Option --target is required.");
            if (!line.Has("out", out var outPath)) throw new UsageException("Option --out is required.");
            if (line.Has("target-insecure") && !line.Has("target-tls")) throw new UsageException("--target-insecure needs --target-tls.");

            ParseTarget(target, out var host, out var targetPort);
            var address = line.Address();
            var port = line.Port();
            var framing = line.Framing();
            if (File.Exists(outPath) && !line.Has("force"))
                throw new InputException($"{outPath} already exists; use --force to overwrite it.");
            var created = ProbeOutput(outPath);
            var saved = false;

            X509Certificate2 certificate = null;
            RecordingProxy proxy = null;
            try
            {
                proxy = new RecordingProxy(address, port, host, targetPort) { Framing = framing };
                if (line.Has("tls")) proxy.Certificate = (certificate = TestCertificate.CreateSelfSigned());
                if (line.Has("target-tls"))
                {
                    proxy.TargetTls = true;
                    if (line.Has("target-insecure"))
                    {
                        proxy.TargetCertificateValidation = (_, __, ___, ____) => true;
                        sink.Error.WriteLine("Warning: --target-insecure accepts any certificate of the target.");
                    }
                }

                // Attached before the proxy can accept a connection, so a client reacting to the line below loses no log line.
                if (!line.Has("quiet")) proxy.Log = text => LogUnlessListening(sink, text);
                proxy.Start();
                sink.WriteLine($"Recording on {Format(proxy.Address, proxy.Port)} -> {target}");

                await WaitForStopAsync(stop).ConfigureAwait(false);
                await proxy.StopAsync().ConfigureAwait(false);

                if (proxy.Recording.Connections.Count == 0)
                {
                    sink.WriteLine($"No connections were recorded; {outPath} was not written.");
                    return 0;
                }

                Save(proxy.Recording.ToJson(), outPath);
                saved = true;
                var count = proxy.Recording.Connections.Count;
                sink.WriteLine($"Saved {count} connection{(count == 1 ? "" : "s")} to {outPath}");
            }
            finally
            {
                proxy?.Dispose();
                certificate?.Dispose();
                if (created && !saved) TryDelete(outPath);
            }

            return 0;
        }

        public static int Convert(string[] args, Sink sink)
        {
            var line = CommandLine.Parse(args, new HashSet<string>(FramingValues) { "out" }, new HashSet<string> { "stx-etx", "force" });
            var path = line.SinglePositional("the recording file");
            // Without a framing option the file gets no server section.
            var framing = line.Has("delimiter", out _) || line.Has("length-prefix", out _) || line.Has("stx-etx") ? line.Framing() : null;
            var hasOut = line.Has("out", out var outPath);
            if (hasOut && File.Exists(outPath) && !line.Has("force"))
                throw new InputException($"{outPath} already exists; use --force to overwrite it.");

            string json;
            try
            {
                json = Recording.Load(path).ToConfigurationJson(framing);
            }
            catch (Exception exception) when (exception is FormatException || exception is IOException || exception is UnauthorizedAccessException || exception is ArgumentException)
            {
                throw new InputException($"{path}: {exception.Message}");
            }

            if (!hasOut)
            {
                sink.WriteLine(json);
                return 0;
            }

            Save(json, outPath);
            sink.WriteLine($"Wrote {outPath}");
            return 0;
        }

        public static async Task<int> ReplayAsync(string[] args, Sink sink, CancellationToken stop)
        {
            var values = new HashSet<string>(FramingValues) { "port", "address", "journal", "keep", "control", "control-address" };
            var flags = new HashSet<string> { "tls", "stx-etx", "quiet" };
            var line = CommandLine.Parse(args, values, flags);
            var path = line.SinglePositional("the recording file");
            var keep = line.Keep();
            var control = line.Control();
            var controlAddress = line.ControlAddress();
            var address = line.Address();
            var port = line.Port();
            var framing = line.Framing();

            var journal = RequestJournalFile.Open(line, sink);
            try
            {
                return await ReplayServeAsync(line, path, keep, control, controlAddress, address, port, framing, journal, sink, stop).ConfigureAwait(false);
            }
            catch
            {
                journal?.Abandon();
                throw;
            }
            finally
            {
                journal?.Dispose();
            }
        }

        private static async Task<int> ReplayServeAsync(CommandLine line, string path, int keep, int? control, IPAddress controlAddress, IPAddress address, int port, IMessageFraming framing,
            RequestJournalFile journal, Sink sink, CancellationToken stop)
        {
            Recording recording;
            try
            {
                recording = Recording.Load(path);
            }
            catch (Exception exception) when (exception is FormatException || exception is IOException || exception is UnauthorizedAccessException)
            {
                throw new InputException($"{path}: {exception.Message}");
            }

            X509Certificate2 certificate = null;
            try
            {
                TcpServerBase listener;
                if (line.Has("tls"))
                {
                    certificate = TestCertificate.CreateSelfSigned();
                    listener = new TcpServerSsl(address, port, certificate, SslProtocols.None) { Framing = framing, MaxBufferedBytes = MaxBufferedBytes };
                }
                else
                {
                    listener = new TcpServer(address, port) { Framing = framing, MaxBufferedBytes = MaxBufferedBytes };
                }

                using (var server = new MockServer(listener))
                {
                    server.Mock.MaxReceivedRequests = keep;
                    server.MaxConnectionRecords = keep;
                    if (journal != null) server.RequestReceived += journal.Write;
                    try
                    {
                        server.Replay(recording);
                    }
                    catch (ArgumentException exception)
                    {
                        throw new InputException($"{path}: {exception.Message}");
                    }

                    // Attached before the server can accept a connection, so a client reacting to the line below loses no log line.
                    if (!line.Has("quiet")) server.Log = text => LogUnlessListening(sink, text);
                    using (var endpoint = CreateControl(control, controlAddress, new[] { server }, keep))
                    {
                        await server.StartAsync().ConfigureAwait(false);
                        if (endpoint != null) await endpoint.StartAsync().ConfigureAwait(false);
                        sink.WriteLine($"Listening on {(line.Has("tls") ? "tls" : "tcp")} {Format(server.Address, server.Port)}");
                        if (endpoint != null) WriteControlLine(sink, endpoint);

                        await WaitForStopAsync(stop).ConfigureAwait(false);
                        if (endpoint != null) await endpoint.StopAsync().ConfigureAwait(false);
                        await server.StopAsync().ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                certificate?.Dispose();
            }

            return 0;
        }

        /// <summary>Creates the control endpoint for <paramref name="servers"/> (not started); null when <c>--control</c> is not given.</summary>
        private static ControlEndpoint CreateControl(int? port, IPAddress address, IReadOnlyList<MockServer> servers, int keep)
        {
            if (port == null) return null;
            if (port.Value != 0 && servers.Any(server => !(server.Listener is UnixSocketServer) && server.Listener is TcpServerBase && server.Port == port.Value))
                throw new UsageException($"--control must not be the port of the mock server ({port.Value}).");
            return new ControlEndpoint(servers, keep, address, port.Value);
        }

        private static void WriteControlLine(Sink sink, ControlEndpoint endpoint)
        {
            if (!IPAddress.IsLoopback(endpoint.Address))
                sink.Error.WriteLine($"Warning: the control endpoint on {endpoint.Address} has no authentication; anyone who can reach it can read the received requests and change the state.");
            sink.WriteLine($"Control on {Format(endpoint.Address, endpoint.Port)}");
        }

        private static string Transport(MockServer server) =>
            server.Listener is UnixSocketServer ? "unix" : server.Listener is UdpServer ? "udp" : server.Listener is TcpServerSsl ? "tls" : "tcp";

        private static MockServerSet Load(string path, ConfigurationOverrides overrides)
        {
            try
            {
                if (overrides.Port != null)
                {
                    var fullPath = Path.GetFullPath(path);
                    if (MockConfiguration.ServerCount(File.ReadAllText(fullPath), Path.GetDirectoryName(fullPath)) > 1)
                        throw new UsageException($"{path} has several servers; --port cannot be used.");
                }

                return MockServerSet.FromFile(path, overrides);
            }
            catch (ArgumentException exception) when (exception.ParamName == "overrides")
            {
                // The core message without its " (Parameter 'overrides')" suffix.
                var message = exception.Message;
                var suffix = message.IndexOf(" (Parameter", StringComparison.Ordinal);
                throw new InputException($"{path}: {(suffix >= 0 ? message.Substring(0, suffix) : message)}");
            }
            catch (Exception exception) when (IsInputError(exception))
            {
                throw new InputException($"{path}: {exception.Message}");
            }
        }

        private static bool IsInputError(Exception exception) =>
            exception is FormatException || exception is IOException || exception is UnauthorizedAccessException || exception is ArgumentException;

        private static async Task WaitForStopAsync(CancellationToken stop)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The stop signal is the normal way to end.
            }
        }

        /// <summary>The tool prints its own "Listening on" / "Recording on" line, so the core's equivalent trace is dropped.</summary>
        private static void LogUnlessListening(Sink sink, string text)
        {
            if (text.Contains("] listening on ") || text.Contains("] recording proxy listening on ")) return;
            sink.Log(text);
        }

        /// <summary>Proves <paramref name="outPath"/> can be written before anything starts; true when the probe created the file.</summary>
        private static bool ProbeOutput(string outPath)
        {
            var existed = File.Exists(outPath);
            try
            {
                var options = new FileStreamOptions
                {
                    Mode = existed ? FileMode.Open : FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.ReadWrite
                };
                // Only a mode that creates the file may set it.
                if (!existed && !OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using (new FileStream(outPath, options))
                {
                }
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException
                                              || exception is ArgumentException || exception is NotSupportedException)
            {
                throw new InputException($"Cannot write {outPath}: {exception.Message}");
            }

            return !existed;
        }

        /// <summary>
        /// Saves to a new file with a random name next to <paramref name="outPath"/> and moves it over the target, so a failed save
        /// never destroys an existing file and a file or symlink at a predictable name is never followed.
        /// </summary>
        private static void Save(string text, string outPath)
        {
            var bytes = new UTF8Encoding(false).GetBytes(text);
            var suffix = new byte[4];
            using (var random = RandomNumberGenerator.Create())
                random.GetBytes(suffix);
            var temporary = outPath + "." + BitConverter.ToString(suffix).Replace("-", "").ToLowerInvariant() + ".tmp";
            try
            {
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                using (var stream = new FileStream(temporary, options))
                    stream.Write(bytes, 0, bytes.Length);
                File.Move(temporary, outPath, true);
            }
            catch
            {
                TryDelete(temporary);
                throw;
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                // Best effort cleanup.
            }
        }

        private static string Format(IPAddress address, int port) =>
            address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{address}]:{port}" : $"{address}:{port}";

        private static void ParseTarget(string target, out string host, out int port)
        {
            // host:port or [ipv6]:port; a bare IPv6 address such as ::1 is ambiguous and rejected.
            var colon = target.LastIndexOf(':');
            host = colon > 0 ? target.Substring(0, colon) : "";
            if (host.StartsWith("[", StringComparison.Ordinal) && host.EndsWith("]", StringComparison.Ordinal))
                host = host.Substring(1, host.Length - 2);
            else if (host.Contains(':') || host.Contains('[') || host.Contains(']'))
                host = "";

            if (host.Length == 0 || !int.TryParse(target.Substring(colon + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out port) || port < 1 || port > 65535)
            {
                port = 0;
                throw new UsageException($"--target must be <host>:<port> or [<ipv6>]:<port> with a port from 1 to 65535, not \"{target}\".");
            }
        }
    }
}
