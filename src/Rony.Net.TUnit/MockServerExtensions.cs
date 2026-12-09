using System;
using TUnit.Core;

namespace Rony.Net.TUnit
{
    /// <summary>TUnit helpers for <see cref="MockServer"/>.</summary>
    public static class MockServerExtensions
    {
        /// <summary>
        /// Writes the server's log to the output of the current test (<c>TestContext.Current.OutputWriter</c>). Call it
        /// inside the test (or its setup); for a server shared between tests, call it at the start of every test.
        /// </summary>
        public static MockServer LogToTestContext(this MockServer server)
        {
            if (server == null) throw new ArgumentNullException(nameof(server));
            var context = TestContext.Current ?? throw new InvalidOperationException("LogToTestContext must be called while a TUnit test is running.");
            // Captured now: the server logs from background threads, outside the test's context.
            var writer = context.OutputWriter;
            server.Log = writer.WriteLine;
            return server;
        }
    }
}
