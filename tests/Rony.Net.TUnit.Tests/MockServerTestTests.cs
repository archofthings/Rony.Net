using Rony.Interfaces;
using Rony.Listeners;
using Rony.Net;
using Rony.Net.TUnit;
using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Rony.Net.TUnit.Tests
{
    public class MockServerTestTests : MockServerTest
    {
        [Test]
        public async Task Client_Gets_Pong()
        {
            //Arrange
            Server.Mock.Send("PING").Receive("PONG");

            //Act
            var response = await SendAsync(Server.Port, "PING");

            //Assert
            await Assert.That(response).IsEqualTo("PONG");
            await Assert.That(Server.Log).IsNotNull();
            Server.Should().HaveReceived("PING", Times.Once());
        }

        [Test]
        public async Task Every_Test_Should_Get_A_New_Server()
        {
            //Arrange
            var first = Server;

            //Act
            Dispose();

            //Assert
            await Assert.That(first.Active).IsFalse();
            await Assert.That(Server).IsNotSameReferenceAs(first);
            await Assert.That(Server.Active).IsTrue();
        }

        private static MockServer _serverOfPreviousTest;

        [Test]
        public async Task Hook_Should_Dispose_The_Server_After_The_Test()
        {
            _serverOfPreviousTest = Server;
            await Assert.That(Server.Active).IsTrue();
        }

        [Test]
        [DependsOn(nameof(Hook_Should_Dispose_The_Server_After_The_Test))]
        public async Task Server_Of_The_Previous_Test_Should_Be_Disposed()
        {
            await Assert.That(_serverOfPreviousTest.Active).IsFalse();
        }

        [Test]
        public async Task After_Hook_Should_Fail_On_Unmatched_Requests_When_Asked()
        {
            //Arrange
            VerifyAllRequestsMatchedAfterTest = true;
            Server.Mock.Match("nobody configured this");
            var server = Server;

            //Act & Assert
            await Assert.That(() => Dispose()).Throws<MockVerificationException>();
            await Assert.That(server.Active).IsFalse();
            VerifyAllRequestsMatchedAfterTest = false;
        }

        [Test]
        public async Task LogToTestContext_Should_Write_From_Background_Threads()
        {
            //Arrange
            using var server = new MockServer(new TcpServer(0)).LogToTestContext();

            //Act & Assert
            await Task.Run(() => server.Log("from another thread {0} with braces"));
        }

        private static async Task<string> SendAsync(int port, string request)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, port);
            var stream = client.GetStream();
            await stream.WriteAsync(request.GetBytes());
            var buffer = new byte[1024];
            var read = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            return buffer[..read].GetString();
        }
    }

    public class UdpMockServerTests : MockServerTest
    {
        protected override IListener CreateListener() => new UdpServer("127.0.0.1", 0);

        [Test]
        public async Task CreateListener_Should_Choose_The_Transport()
        {
            await Assert.That(Server.Active).IsTrue();
            await Assert.That(() => Server.VerifyConnections(Times.Never())).Throws<NotSupportedException>();
        }
    }
}
