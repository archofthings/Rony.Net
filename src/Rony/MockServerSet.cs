using Rony.Handlers;
using Rony.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace Rony.Net
{
    /// <summary>
    /// Several <see cref="MockServer"/>s from one configuration (the <c>servers</c> array, see the wiki page "Configuration Files"),
    /// for example the TCP and the UDP port of one device. All servers share one <see cref="Mock"/>: the same rules, the same
    /// scenario state and the same journal of received requests.
    /// </summary>
    public sealed class MockServerSet : IDisposable, IAsyncDisposable
    {
        private MockServerSet(List<MockServer> servers)
        {
            Servers = servers;
            Mock = servers[0].Mock;
        }

        /// <summary>The servers in the order of the configuration.</summary>
        public IReadOnlyList<MockServer> Servers { get; }

        /// <summary>The rules, state and received requests shared by all servers: <c>Servers[0].Mock</c> at creation, the same object as <c>Servers[i].Mock</c>.</summary>
        public RequestHandler Mock { get; }

        /// <summary>
        /// Creates the servers from a configuration in JSON (file format version 1); a file with a single <c>server</c> gives one server.
        /// The servers are not started. <paramref name="overrides"/> replaces the address of every server; its port is not allowed with more than one server.
        /// </summary>
        /// <param name="json">The configuration.</param>
        /// <param name="baseDirectory">The directory relative paths inside the configuration are resolved against (null means the current directory).</param>
        /// <param name="overrides">Values that replace the configuration (null means none).</param>
        /// <exception cref="ArgumentNullException"><paramref name="json"/> is null.</exception>
        /// <exception cref="FormatException">The text is not valid JSON or the configuration is invalid; the message names the problem and where it is.</exception>
        /// <exception cref="ArgumentException">A port override with more than one server, or an override for the transport <c>unix</c> or one that does not fit <c>dualMode</c>.</exception>
        public static MockServerSet FromJson(string json, string baseDirectory = null, ConfigurationOverrides overrides = null) =>
            new MockServerSet(MockConfiguration.CreateServers(json, baseDirectory, overrides));

        /// <summary>Like <see cref="FromJson"/>, reading the JSON from a file; relative paths inside the file are resolved against its directory.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
        /// <exception cref="FileNotFoundException">The file does not exist.</exception>
        /// <exception cref="DirectoryNotFoundException">The directory of the file does not exist.</exception>
        /// <exception cref="FormatException">The content is not valid JSON or the configuration is invalid.</exception>
        /// <exception cref="ArgumentException">See <see cref="FromJson"/>.</exception>
        public static MockServerSet FromFile(string path, ConfigurationOverrides overrides = null)
        {
            if (path == null) throw new ArgumentNullException(nameof(path));
            var fullPath = Path.GetFullPath(path);
            return FromJson(File.ReadAllText(fullPath), Path.GetDirectoryName(fullPath), overrides);
        }

        /// <summary>Replaces the shared rules with those of a configuration, like <see cref="MockServer.ReloadJson"/>; the <c>server</c> or <c>servers</c> section is checked but not applied. The <c>rules reloaded</c> log line comes from the first server.</summary>
        /// <param name="json">The configuration.</param>
        /// <param name="baseDirectory">The directory relative paths inside the configuration are resolved against (null means the current directory).</param>
        /// <exception cref="ArgumentNullException"><paramref name="json"/> is null.</exception>
        /// <exception cref="FormatException">The text is not valid JSON or the configuration is invalid; the rules stay as they are.</exception>
        public void ReloadJson(string json, string baseDirectory = null) => Servers[0].ReloadJson(json, baseDirectory);

        /// <summary>Like <see cref="ReloadJson"/>, reading the JSON from a file; relative paths inside the file are resolved against its directory.</summary>
        /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
        /// <exception cref="FileNotFoundException">The file does not exist.</exception>
        /// <exception cref="FormatException">The content is not valid JSON or the configuration is invalid.</exception>
        public void ReloadFile(string path) => Servers[0].ReloadFile(path);

        /// <summary>Starts all servers. When one fails to start, the others are stopped again and the exception is thrown.</summary>
        public void Start()
        {
            try
            {
                foreach (var server in Servers) server.Start();
            }
            catch
            {
                try
                {
                    Stop();
                }
                catch (Exception)
                {
                    // The start exception is the one the caller needs.
                }

                throw;
            }
        }

        /// <summary>Stops all servers; when one throws, the others are still stopped and the first exception is thrown after that.</summary>
        public void Stop()
        {
            Exception first = null;
            foreach (var server in Servers)
            {
                try
                {
                    server.Stop();
                }
                catch (Exception exception)
                {
                    first = first ?? exception;
                }
            }

            if (first != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }

        /// <summary>Stops all servers and waits until they have stopped; when one throws, the others are still stopped.</summary>
        public async Task StopAsync()
        {
            Exception first = null;
            foreach (var server in Servers)
            {
                try
                {
                    await server.StopAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    first = first ?? exception;
                }
            }

            if (first != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }

        /// <summary>Stops and disposes all servers; when one throws, the others are still disposed.</summary>
        public void Dispose()
        {
            Exception first = null;
            foreach (var server in Servers)
            {
                try
                {
                    server.Dispose();
                }
                catch (Exception exception)
                {
                    first = first ?? exception;
                }
            }

            if (first != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }

        /// <summary>Stops and disposes all servers; when one throws, the others are still disposed.</summary>
        public async ValueTask DisposeAsync()
        {
            Exception first = null;
            foreach (var server in Servers)
            {
                try
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    first = first ?? exception;
                }
            }

            if (first != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }
    }
}
