using Rony.Listeners;
using Rony.Net;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace Rony.FunctionalTests
{
    /// <summary>ForwardTo: requests passed through to a real server (a second mock server) and its bytes relayed back.</summary>
    public class PassThroughTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

        private static MockServer LineServer()
        {
            var server = new MockServer(new TcpServer(0) { Framing = MessageFraming.Delimiter("\n") });
            return server;
        }

        private sealed class Client : IDisposable
        {
            private readonly TcpClient _client;
            private readonly StreamReader _reader;

            private Client(TcpClient client)
            {
                _client = client;
                _reader = new StreamReader(client.GetStream(), Encoding.UTF8);
            }

            public static async Task<Client> ConnectAsync(int port)
            {
                var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port);
                return new Client(client);
            }

            public Task SendAsync(string line) => _client.GetStream().WriteAsync(Encoding.UTF8.GetBytes(line + "\n")).AsTask();

            /// <summary>The next line, or null once the connection was closed.</summary>
            public async Task<string> ReadLineAsync()
            {
                try
                {
                    return await _reader.ReadLineAsync().WaitAsync(Timeout);
                }
                catch (IOException)
                {
                    return null;
                }
            }

            public void Dispose() => _client.Dispose();
        }

        [Fact]
        public async Task ForwardTo_Should_Pass_Unmatched_Requests_To_The_Real_Server_Over_One_Connection()
        {
            //Arrange
            using var real = LineServer();
            real.Mock.Send("LIST").Receive("real list");
            real.Mock.Send("COUNT").Receive("real count");
            real.Start();
            using var server = LineServer();
            server.Mock.Send("PING").Receive("PONG");
            server.Mock.OnUnmatched().ForwardTo("127.0.0.1", real.Port);
            server.Start();
            using var client = await Client.ConnectAsync(server.Port);

            //Act
            await client.SendAsync("PING");
            var pong = await client.ReadLineAsync();
            await client.SendAsync("LIST");
            var list = await client.ReadLineAsync();
            await client.SendAsync("COUNT");
            var count = await client.ReadLineAsync();

            //Assert
            Assert.Equal("PONG", pong);
            Assert.Equal("real list", list);
            Assert.Equal("real count", count);
            real.VerifyConnections(Times.Once());
            Assert.Equal(new[] { "LIST", "COUNT" }, real.Mock.ReceivedRequests.Select(r => r.BodyString).ToArray());
            Assert.Equal(new[] { true, false, false }, server.Mock.ReceivedRequests.Select(r => r.Matched).ToArray());
        }

        [Fact]
        public async Task ForwardTo_On_A_Matched_Rule_Should_Forward_And_Record_As_Matched()
        {
            //Arrange
            using var real = LineServer();
            real.Mock.Send("LIST").Receive("real list");
            real.Start();
            using var server = LineServer();
            server.Mock.Send("LIST").ForwardTo("127.0.0.1", real.Port);
            server.Start();
            using var client = await Client.ConnectAsync(server.Port);

            //Act
            await client.SendAsync("LIST");
            var list = await client.ReadLineAsync();

            //Assert
            Assert.Equal("real list", list);
            var received = Assert.Single(server.Mock.ReceivedRequests);
            Assert.True(received.Matched);
        }

        [Fact]
        public async Task ForwardTo_Should_Close_The_Upstream_When_The_Client_Closes()
        {
            //Arrange
            using var real = LineServer();
            real.Mock.Send("HELLO").Receive("hi"); // replies but keeps the connection open, unlike an unmatched request
            real.Start();
            using var server = LineServer();
            server.Mock.OnUnmatched().ForwardTo("127.0.0.1", real.Port);
            server.Start();
            using var client = await Client.ConnectAsync(server.Port);
            await client.SendAsync("HELLO");
            await real.WaitForConnectionAsync(Timeout);
            await client.ReadLineAsync();

            //Act
            client.Dispose();

            //Assert
            await real.WaitForAllConnectionsClosedAsync(Timeout);
        }

        [Fact]
        public async Task ForwardTo_Should_Close_The_Upstream_When_The_Server_Stops()
        {
            //Arrange
            using var real = LineServer();
            real.Mock.Send("HELLO").Receive("hi"); // replies but keeps the connection open, unlike an unmatched request
            real.Start();
            using var server = LineServer();
            server.Mock.OnUnmatched().ForwardTo("127.0.0.1", real.Port);
            server.Start();
            using var client = await Client.ConnectAsync(server.Port);
            await client.SendAsync("HELLO");
            await real.WaitForConnectionAsync(Timeout);

            //Act
            await server.StopAsync();

            //Assert
            await real.WaitForAllConnectionsClosedAsync(Timeout);
        }

        [Fact]
        public async Task OnConnect_ForwardTo_Should_Relay_The_Greeting_Of_The_Real_Server()
        {
            //Arrange
            using var real = LineServer();
            real.Mock.OnConnect().Receive("220 real");
            real.Start();
            using var server = LineServer();
            server.Mock.OnConnect().ForwardTo("127.0.0.1", real.Port);
            server.Start();

            //Act
            using var client = await Client.ConnectAsync(server.Port);

            //Assert
            Assert.Equal("220 real", await client.ReadLineAsync());
        }

        [Fact]
        public async Task ForwardTo_Should_Close_The_Client_When_The_Target_Is_Unreachable()
        {
            //Arrange
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var freePort = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            using var server = LineServer();
            server.Mock.OnUnmatched().ForwardTo("127.0.0.1", freePort);
            server.Start();
            using var client = await Client.ConnectAsync(server.Port);

            //Act
            await client.SendAsync("HELLO");

            //Assert
            Assert.Null(await client.ReadLineAsync());
        }

        [Fact]
        public async Task ForwardTo_Should_Close_The_Client_When_The_Real_Server_Disconnects()
        {
            //Arrange
            using var real = LineServer();
            real.Mock.Send("BYE").Disconnect();
            real.Start();
            using var server = LineServer();
            server.Mock.OnUnmatched().ForwardTo("127.0.0.1", real.Port);
            server.Start();
            using var client = await Client.ConnectAsync(server.Port);

            //Act
            await client.SendAsync("BYE");

            //Assert
            Assert.Null(await client.ReadLineAsync());
        }

        [Fact]
        public async Task ForwardTo_With_Tls_Should_Relay_The_Reply_Of_A_Tls_Server()
        {
            //Arrange
            using var real = new MockServer(new TcpServerSsl(0, SharedCertificate.Instance, SslProtocols.None) { Framing = MessageFraming.Delimiter("\n") });
            real.Mock.Send("HELLO").Receive("secure hi");
            real.Start();
            using var server = LineServer();
            server.Mock.OnUnmatched().ForwardTo("127.0.0.1", real.Port, tls: true, certificateValidation: (_, _, _, _) => true);
            server.Start();
            using var client = await Client.ConnectAsync(server.Port);

            //Act
            await client.SendAsync("HELLO");

            //Assert
            Assert.Equal("secure hi", await client.ReadLineAsync());
        }

        [Fact]
        public async Task ForwardTo_Should_Log_And_Send_No_Reply_On_A_Listener_That_Cannot_Forward()
        {
            //Arrange
            using var server = new MockServer(new UdpServer(0));
            var logged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            server.Log = line =>
            {
                if (line.Contains("cannot forward")) logged.TrySetResult(true);
            };
            server.Mock.OnUnmatched().ForwardTo("127.0.0.1", 1);
            server.Start();
            using var client = new UdpClient();

            //Act
            await client.SendAsync(new byte[] { 1 }, 1, new IPEndPoint(IPAddress.Loopback, server.Port));

            //Assert
            await logged.Task.WaitAsync(Timeout);
            Assert.Equal(0, client.Available);
        }
    }
}
