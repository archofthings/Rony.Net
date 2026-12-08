using Rony.Helpers;
using Rony.Interfaces;
using Rony.Models;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Rony.Listeners
{
    /// <summary>
    /// The upstream connections of forwarded requests: one per client connection and target, opened by the first forwarded
    /// request and ended with the client connection. A background pump relays what the target sends to the client.
    /// </summary>
    internal sealed class PassThrough
    {
        private readonly IFaultInjectionListener _listener;
        private readonly Func<object, Task> _close;
        private readonly Func<object, bool> _isOpen;
        private readonly Action<string> _trace;
        private readonly ConcurrentDictionary<(object Sender, string Host, int Port, bool Tls), Upstream> _upstreams =
            new ConcurrentDictionary<(object, string, int, bool), Upstream>();
        private readonly ConcurrentDictionary<Task, byte> _pumps = new ConcurrentDictionary<Task, byte>();

        public PassThrough(IFaultInjectionListener listener, Func<object, Task> close, Func<object, bool> isOpen, Action<string> trace)
        {
            _listener = listener;
            _close = close;
            _isOpen = isOpen;
            _trace = trace;
        }

        /// <summary>The pump tasks that are still running.</summary>
        public Task[] RunningPumps => _pumps.Keys.Where(pump => !pump.IsCompleted).ToArray();

        /// <summary>Forwards <paramref name="request"/> (empty: only connect) for <paramref name="step"/>. Never throws, except when cancelled.</summary>
        public async Task ForwardAsync(ResponseStep step, byte[] request, object sender, string label, CancellationToken cancellationToken)
        {
            var key = (sender, step.ForwardHost, step.ForwardPort, step.ForwardTls);
            var target = $"{step.ForwardHost}:{step.ForwardPort}";
            Upstream upstream;
            try
            {
                if (!_upstreams.TryGetValue(key, out upstream))
                {
                    // Requests of one connection run one after another, so there is no second creator for this key.
                    upstream = new Upstream();
                    _upstreams[key] = upstream;
                    _trace($"{label} connecting to {target}");
                    try
                    {
                        // Stopping the server disposes the upstream, which ends a connect or handshake in progress.
                        using (cancellationToken.Register(() => upstream.Dispose()))
                            await upstream.ConnectAsync(step).ConfigureAwait(false);
                        if (upstream.IsDisposed) throw new ObjectDisposedException(nameof(Upstream));
                    }
                    catch (Exception exception)
                    {
                        await EndAsync(key, upstream, sender, $"{label} could not connect to {target}: {LogText.Describe(exception)}").ConfigureAwait(false);
                        return;
                    }

                    // The client may have closed while connecting (its close ran before this entry was visible).
                    if (cancellationToken.IsCancellationRequested || !_isOpen(sender))
                    {
                        Remove(key, upstream);
                        return;
                    }

                    _trace($"{label} connected to {target}");
                    var pump = Task.Run(() => PumpAsync(key, upstream, label, target));
                    _pumps[pump] = 0;
                    _ = pump.ContinueWith(done => _pumps.TryRemove(done, out _), TaskScheduler.Default);
                }

                if (request.Length == 0) return;
                try
                {
                    var framed = _listener.Frame(request);
                    await upstream.Stream.WriteAsync(framed, 0, framed.Length, cancellationToken).ConfigureAwait(false);
                    await upstream.Stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                    _trace($"{label} forwarded {ByteFormatter.Describe(request)} to {target}");
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    await EndAsync(key, upstream, sender, $"{label} writing to {target} failed: {LogText.Describe(exception)}; closing the connection").ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (!(exception is OperationCanceledException))
            {
                _trace($"{label} could not forward to {target}: {LogText.Describe(exception)}");
            }
        }

        /// <summary>Ends the upstream connections of a closed client connection.</summary>
        public void CloseConnectionsOf(object sender)
        {
            foreach (var entry in _upstreams.Where(e => e.Key.Sender == sender).ToArray())
                Remove(entry.Key, entry.Value);
        }

        /// <summary>Ends every upstream connection (the server stops).</summary>
        public void CloseAll()
        {
            foreach (var entry in _upstreams.ToArray())
                Remove(entry.Key, entry.Value);
        }

        private void Remove((object Sender, string Host, int Port, bool Tls) key, Upstream upstream)
        {
            upstream.Dispose();
            RemoveEntry(key, upstream);
        }

        private void RemoveEntry((object Sender, string Host, int Port, bool Tls) key, Upstream upstream) =>
            ((ICollection<KeyValuePair<(object Sender, string Host, int Port, bool Tls), Upstream>>)_upstreams)
                .Remove(new KeyValuePair<(object Sender, string Host, int Port, bool Tls), Upstream>(key, upstream));

        /// <summary>Disposes the upstream and closes the client connection, unless the upstream was already ended by the client closing or the server stopping.</summary>
        private async Task EndAsync((object Sender, string Host, int Port, bool Tls) key, Upstream upstream, object sender, string message)
        {
            var first = upstream.Dispose();
            RemoveEntry(key, upstream);
            if (!first) return;

            _trace(message);
            try
            {
                await _close(sender).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The client is already gone.
            }
        }

        private async Task PumpAsync((object Sender, string Host, int Port, bool Tls) key, Upstream upstream, string label, string target)
        {
            var buffer = new byte[16 * 1024];
            var message = $"{label} {target} closed the connection; closing the connection";
            try
            {
                while (true)
                {
                    var read = await upstream.Stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                    if (read == 0) break;

                    var data = new byte[read];
                    Buffer.BlockCopy(buffer, 0, data, 0, read);
                    await _listener.SendRawAsync(data, key.Sender).ConfigureAwait(false);
                    _trace($"{label} relayed {ByteFormatter.Describe(data)} from {target}");
                }
            }
            catch (Exception exception)
            {
                message = $"{label} relaying from {target} failed: {LogText.Describe(exception)}; closing the connection";
            }

            await EndAsync(key, upstream, key.Sender, message).ConfigureAwait(false);
        }

        private sealed class Upstream
        {
            private readonly TcpClient _client = new TcpClient();
            private volatile Stream _stream;
            private int _disposed;

            public Stream Stream => _stream;

            public bool IsDisposed => Volatile.Read(ref _disposed) == 1;

            public async Task ConnectAsync(ResponseStep step)
            {
                await _client.ConnectAsync(step.ForwardHost, step.ForwardPort).ConfigureAwait(false);
                Stream stream = _client.GetStream();
                _stream = stream;
                if (step.ForwardTls)
                {
                    var ssl = new SslStream(stream, false, step.ForwardValidation);
                    _stream = ssl;
                    await ssl.AuthenticateAsClientAsync(step.ForwardHost).ConfigureAwait(false);
                }
            }

            /// <summary>Closes the connection; returns true for the call that did it.</summary>
            public bool Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 1) return false;
                _stream?.Dispose();
                _client.Dispose();
                return true;
            }
        }
    }
}
