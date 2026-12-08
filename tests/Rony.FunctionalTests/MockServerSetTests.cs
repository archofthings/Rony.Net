using Rony.Net;
using System;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace Rony.FunctionalTests
{
    /// <summary>A <c>MockServerSet</c> of a TCP and a UDP server from one configuration, over real sockets.</summary>
    public class MockServerSetTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

        private const string Config = @"{
  ""version"": 1,
  ""servers"": [
    { ""transport"": ""tcp"", ""port"": 0 },
    { ""transport"": ""udp"", ""port"": 0 }
  ],
  ""rules"": [
    { ""request"": ""PING"", ""reply"": ""PONG"" },
    { ""request"": ""LOGIN"", ""reply"": ""OK"", ""goTo"": ""in"" },
    { ""request"": ""WHO"", ""state"": ""in"", ""reply"": ""bob"" },
    { ""request"": ""WHO"", ""reply"": ""nobody"" }
  ]
}";

        private static async Task<string> TcpAsync(TcpClient client, string request)
        {
            var stream = client.GetStream();
            await stream.WriteAsync(Encoding.UTF8.GetBytes(request));
            var buffer = new byte[64];
            var read = await stream.ReadAsync(buffer, 0, buffer.Length).WaitAsync(Timeout);
            return Encoding.UTF8.GetString(buffer, 0, read);
        }

        private static async Task<string> UdpAsync(UdpClient client, int port, string request)
        {
            await client.SendAsync(Encoding.UTF8.GetBytes(request), request.Length, "127.0.0.1", port);
            return Encoding.UTF8.GetString((await client.ReceiveAsync().WaitAsync(Timeout)).Buffer);
        }

        [Fact]
        public async Task Servers_Should_Share_Rules_State_And_Journal_And_Close_On_Dispose()
        {
            using var tcp = new TcpClient();
            using (var set = MockServerSet.FromJson(Config))
            {
                set.Start();
                using var udp = new UdpClient();
                await tcp.ConnectAsync(IPAddress.Loopback, set.Servers[0].Port);
                var udpPort = set.Servers[1].Port;

                Assert.Equal("PONG", await TcpAsync(tcp, "PING"));
                Assert.Equal("PONG", await UdpAsync(udp, udpPort, "PING"));
                Assert.Equal("nobody", await UdpAsync(udp, udpPort, "WHO"));
                Assert.Equal("OK", await TcpAsync(tcp, "LOGIN"));
                Assert.Equal("bob", await UdpAsync(udp, udpPort, "WHO"));

                Assert.Equal(5, set.Mock.ReceivedRequests.Count);
                set.Servers[0].Should().HaveReceived("PING", Times.Exactly(2));
                set.Servers[1].Should().HaveReceived("LOGIN");
            }

            var buffer = new byte[1];
            Assert.Equal(0, await tcp.GetStream().ReadAsync(buffer, 0, 1).WaitAsync(Timeout));
        }

        [Fact]
        public void Start_Should_Stop_The_Started_Servers_When_One_Fails()
        {
            var busy = new TcpListener(IPAddress.Loopback, 0);
            busy.Start();
            try
            {
                var port = ((IPEndPoint)busy.LocalEndpoint).Port;
                using var set = MockServerSet.FromJson("{ \"version\": 1, \"servers\": [ { \"port\": 0 }, { \"port\": " + port + " } ] }");

                Assert.ThrowsAny<Exception>(set.Start);

                Assert.False(set.Servers[0].Active);
            }
            finally
            {
                busy.Stop();
            }
        }
    }
}
