# Rony.Net.TUnit

[TUnit](https://tunit.dev) integration for [Rony.Net](https://github.com/archofthings/Rony.Net), the TCP, TLS, UDP and Unix socket mock server for .NET tests.
Works with TUnit 1.0 and later (tested with 1.0.0 and the latest 1.x), on .NET 8 and later.

- `MockServerTest`: a base class that gives every test its own started mock server, writes the server's log to the
  test output, and disposes the server when the test ends (through `ITestEndEventReceiver`, so a strict-mode failure fails the test). A derived class with its own clean-up overrides `Dispose(bool)` and calls the base.
- `server.LogToTestContext()`: send any server's log to the current test's output.

```csharp
using Rony.Net;
using Rony.Net.TUnit;
using TUnit.Core;

public class PingTests : MockServerTest
{
    [Test]
    public async Task Client_gets_pong()
    {
        Server.Mock.Send("PING").Receive("PONG");

        // ... run the code under test against 127.0.0.1:Server.Port ...

        Server.Should().HaveReceived("PING", Times.Once());
    }
}
```

Override `CreateListener()` for TLS, UDP or message framing, and set `VerifyAllRequestsMatchedAfterTest = true` to
fail tests whose client sent a request without a configured response.

Documentation: [Test Framework Integration](https://github.com/archofthings/Rony.Net/wiki/Test-Framework-Integration).
