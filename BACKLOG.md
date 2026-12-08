# Backlog

Proposed work for Rony.Net after 1.5.0. Nothing here is started or promised. The numbers are the ones used in the
1.1 planning, so they have gaps (1–5, 12 and 14 shipped in 1.1.0; 6, 7, 8 and 16 in 1.2.0; 9 and 13 in 1.3.0; 10, 11 and 15 in 1.4.0; 17 to 20, 34 and the improvements I2 to I10 in 1.5.0; see `CHANGELOG.md`).

To start an item: `/new-feature <item>` gives the checklist. When an item ships, remove it here and describe it in
`CHANGELOG.md`. An improvement that is fixed is also removed from `docs/wiki/Known-Issues.md`.

## Plan

Related items are grouped so that each version has one theme. The version numbers are a proposal, not a promise.

| Version | Theme | Items |
|---|---|---|
| 1.6.0 | Files and proxying: say more in a file, mock only a part | 21, 22, 24, 29, 35 (in this order; 23 is done) |
| 1.7.0 | Network conditions: resilience testing | 30, 31 |
| 1.8.0 | Binary, long-lived and well-known protocols | 26, 27, 36, 33 |
| any time | Small and independent | 37, 38, 39 |
| later | Waiting for a request | 25, 28, 32, 40 |

1.6.0, 1.7.0 and 1.8.0 do not depend on each other and can swap; items 29 and 31 build on the pass-through
(`ForwardTo`, done in 1.6.0). Within 1.6.0, item 21 comes before 22 and 24 because they add to the file format it
extends, and 24 before 29. Item 36 comes before the SMTP recipe of item 33.

Items 29 to 34 come from a look at what comparable tools offer (mountebank, Toxiproxy, MockServer's TCP chaos profile,
Mockly) in October 2026; they are the features those tools have for raw TCP that Rony.Net lacks. Items 35 to 40 and
the order come from a second look in December 2026 (WireMock, MockServer, Mockoon, mockd); the repository had no open
issues then, so the order is a judgement, not measured demand.

## 1.6.0: files and proxying

What a file can say, and mocking only a part of a real service.

- **21. Several listeners in one file:** a `servers` array, so one configuration and one `rony run` serve, for example,
  the TCP and the UDP port of the same device, sharing rules and state where asked.
- **22. Faults in configuration files:** truncated, corrupted, chunked and throttled responses, and failing TLS
  handshakes, which today need code.
- **24. Recording to configuration file:** `rony convert <recording.json>` and an API for it, so a recording becomes an
  editable configuration instead of being rewritten by hand.
- **29. Learn mode: record on the first miss.** With pass-through (`ForwardTo`) an unmatched request is forwarded once and
  its answer is kept as a rule, so the next identical request is answered without the real server; the learned rules
  can be saved as a configuration file (item 24). What mountebank calls `proxyOnce`.
- **35. Reply templating in configuration files:** today a text `reply` only takes capture groups (`$1`, `${name}`).
  Add values a file cannot compute: the current time, a counter, a random number or id, and bytes of the request.
  Covers most of what item 32 is for.

## 1.7.0: network conditions

Today faults belong to a rule (`After`, `InChunks`, `Throttled`, `Truncated`, `ResetConnection`). Resilience tests want
them on the whole server, switchable in the middle of a test.

- **30. Network conditions on the server:** `server.Network` with latency (and jitter), bandwidth, slicing into small
  pieces, closing after N bytes, slow close, never closing (a half-open peer), accepting but answering nothing ("down"),
  and not reading at all, so the client's sends block and its write timeout is tested. Each can apply to every
  connection or with a probability (seeded, so a test is repeatable), and can be changed while the server runs; also in
  configuration files and through the control endpoint of item 17. The set matches the "toxics" of Toxiproxy.
- **31. A fault-injecting proxy:** the same conditions between a client and a real server, for example a database in a
  container: `new FaultProxy(targetHost, targetPort)` relays unchanged until a test turns a condition on. An
  in-process alternative to Toxiproxy for .NET tests, and `rony proxy` for everything else. Builds on the pass-through
  (`ForwardTo`, `src/Rony/Listeners/PassThrough.cs`).

## 1.8.0: binary, long-lived and well-known protocols

- **26. Byte patterns:** matching with wildcards and masks, such as `Send(BytePattern.Parse("02 ?? ?? 10 *"))`, and replies
  that copy bytes from the request (echo a sequence number); also in configuration files. Binary protocols need a
  hand-written predicate today.
- **27. Scheduled server messages:** `OnConnect().Every(TimeSpan).Send("PING")` for heartbeats and keep-alives, stopping
  with the connection; also in configuration files. Today this needs a loop in the test that calls `BroadcastAsync`.
- **36. STARTTLS:** a rule upgrades a plain connection to TLS after its reply (`.Then...StartTls()`, `"startTls": true`
  in a file), as SMTP, IMAP, LDAP and PostgreSQL do. Not possible today: a listener is either plain or TLS.
- **33. Protocol recipes, then presets:** first wiki recipes with the existing framing and matching for Redis (RESP),
  SMTP and MLLP (HL7). A separate package (`Rony.Net.Protocols`) with helpers, and Modbus TCP and ISO 8583, only when
  the recipes show what is missing.

## Any time: small and independent

- **37. `Rony.Net.TUnit`:** the `MockServerTest` base class and `LogTo(...)` for TUnit, as for the other frameworks.
- **38. `Rony.Net.Aspire`:** `builder.AddRony(...)` runs the `rony` image as an Aspire resource.
- **39. `rony mcp`:** an MCP server on top of the control endpoint, so a coding agent can load rules, read the
  requests and switch the state. MockServer, Mockoon, WireMock and mockd have one.

## Later: waiting for a request

- **25. Configuration files in YAML,** in `Rony.Net.Cli` only, because it needs a parser dependency and the core has
  none. No new capability.
- **28. Windows named pipes:** a `NamedPipeServer` as the Windows counterpart of `UnixSocketServer`, with the same
  feature set and the same limits (no TLS, no RST).
- **32. Replies from a data file:** a rule looks a captured value up in a CSV or JSON file and uses the row in its reply
  (`"lookup"` in a file, a small API in code), so one rule answers for many accounts, devices or products. In code a
  `Receive(...)` function does it already; item 35 covers most file cases.
- **40. A scripted mock client:** the reverse role, connecting to a server under test and playing a conversation, with
  the same matching and assertions. Opens the library to people who test TCP servers.

## Follow-ups

- **F1. Flaky test under load:** `RecordingProxyTests.Bytes_Without_A_Complete_Message_Should_Be_Recorded_Raw_Above_The_Cap`
  failed twice (32 s and 37 s) while several agents built and tested at once, and passed every rerun.
- **F2. CS1998 warning** in `tests/Rony.FunctionalTests/RecordingProxyTests.cs:415`, shown only by the .NET 8 SDK
  compiler (CI), against the 0-warnings rule.

## Ideas, not planned yet

- Named rule sets for the tool: a rule gets a `"group"` and the control endpoint switches a group on or off. Left out
  of item 17 because a state does most of it already: rules with `"state": "outage"` win over rules without a state,
  and `{"command":"state","set":"outage"}` switches them on in one step. Worth building only when someone needs several
  sets active at once, or a switch that survives a `goTo` in the middle of a protocol flow.
- A transcript of a whole conversation as one value, for snapshot tests.

## Not planned

- `RefuseConnections()` without any reset (was I1): the server already accepts every client waiting in the accept queue
  before it closes the listening socket. A client whose handshake completes in the instant between that and the close is
  reset by the operating system, and no socket API closes that gap. It stays in `docs/wiki/Known-Issues.md`.
- HTTP and WebSocket support: mature tools exist for them, and the value of this library is in raw TCP, TLS and UDP.
- `dotnet test` twice took minutes of wall-clock time on macOS although its tests finished in seconds (cause unknown).
  If it happens again, capture `--blame-hang-timeout` and `--diag` output.
