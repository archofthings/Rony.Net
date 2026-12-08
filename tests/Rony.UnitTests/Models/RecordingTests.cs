using Rony.Net;
using Rony.Interfaces;
using Rony.Listeners;
using Rony.Models;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace Rony.Tests.Models
{
    public class RecordingTests
    {
        private const string Valid = @"{
          ""version"": 1,
          ""connections"": [
            { ""id"": 1, ""note"": ""ignored"", ""messages"": [
              { ""from"": ""server"", ""at"": 3, ""text"": ""220 ready"" },
              { ""from"": ""client"", ""text"": ""LOGIN bob\r\n"" },
              { ""from"": ""server"", ""at"": 20, ""closed"": true }
            ] }
          ]
        }";

        [Fact]
        public void Parse_Should_Read_Messages_And_Ignore_Unknown_Properties()
        {
            var messages = Recording.Parse(Valid).Connections.Single().Messages;

            Assert.Equal(3, messages.Count);
            Assert.Equal(RecordedSource.Server, messages[0].Source);
            Assert.Equal("220 ready", messages[0].BodyString);
            Assert.Equal(TimeSpan.FromMilliseconds(3), messages[0].Offset);
            Assert.Equal("LOGIN bob\r\n", messages[1].BodyString);
            Assert.Equal(TimeSpan.Zero, messages[1].Offset);
            Assert.True(messages[2].IsClose);
            Assert.Empty(messages[2].Body);
        }

        [Theory]
        [InlineData(new byte[] { 0x48, 0x69, 0x0D, 0x0A, 0xC3, 0xA9 }, "\"text\"")]
        [InlineData(new byte[0], "\"text\": \"\"")]
        [InlineData(new byte[] { 0x00, 0x01, 0x02, 0xFF }, "\"base64\": \"AAEC/w==\"")]
        [InlineData(new byte[] { 0x41, 0x00 }, "\"base64\"")]
        public void ToJson_Should_Choose_Text_Or_Base64_And_Round_Trip(byte[] body, string expected)
        {
            var json = Recording.Parse(
                "{\"version\":1,\"connections\":[{\"id\":1,\"messages\":[" +
                $"{{\"from\":\"client\",\"at\":7,\"base64\":\"{Convert.ToBase64String(body)}\"}},{{\"from\":\"server\",\"at\":9,\"closed\":true}}]}}]}}").ToJson();

            Assert.Contains(expected, json);
            Assert.Equal(json, Recording.Parse(json).ToJson());
            var message = Recording.Parse(json).Connections[0].Messages[0];
            Assert.Equal(body, message.Body);
            Assert.Equal(TimeSpan.FromMilliseconds(7), message.Offset);
            Assert.True(Recording.Parse(json).Connections[0].Messages[1].IsClose);
        }

        [Theory]
        [InlineData("{\"version\":2,\"connections\":[]}", "version")]
        [InlineData("{\"connections\":[]}", "version")]
        [InlineData("{\"version\":1,\"connections\":[{\"messages\":[{\"text\":\"a\"}]}]}", "connection 1, message 1")]
        [InlineData("{\"version\":1,\"connections\":[{\"messages\":[{\"from\":\"client\",\"text\":\"a\",\"base64\":\"YQ==\"}]}]}", "exactly one")]
        [InlineData("{\"version\":1,\"connections\":[{\"messages\":[{\"from\":\"client\",\"base64\":\"%%\"}]}]}", "base64")]
        [InlineData("{\"version\":1,\"connections\":[{\"messages\":[{\"from\":\"client\",\"closed\":true},{\"from\":\"server\",\"text\":\"a\"}]}]}", "last message")]
        [InlineData("{\"version\":1,", "")]
        [InlineData("{\"version\":1,\"connections\":[{\"messages\":\"oops\"}]}", "messages")]
        [InlineData("{\"version\":1,\"connections\":[{\"messages\":[{\"from\":\"client\",\"at\":-1,\"text\":\"a\"}]}]}", "milliseconds")]
        [InlineData("{\"version\":1,\"connections\":[{\"messages\":[{\"from\":\"client\",\"at\":\"soon\",\"text\":\"a\"}]}]}", "milliseconds")]
        public void Parse_Should_Reject_Malformed_Recordings(string json, string problem)
        {
            var exception = Assert.Throws<FormatException>(() => Recording.Parse(json));

            Assert.Contains(problem, exception.Message);
        }

        [Fact]
        public void Save_And_Load_Should_Round_Trip_Through_A_File()
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".rony.json");
            try
            {
                var recording = Recording.Parse(Valid);

                recording.Save(path);
                recording.Save(path);   // overwrites

                Assert.NotEqual(0xEF, File.ReadAllBytes(path)[0]);   // no byte order mark
                Assert.Equal(recording.ToJson(), Recording.Load(path).ToJson());
            }
            finally
            {
                File.Delete(path);
            }
        }

        private static Recording Converted() => Recording.Parse(@"{ ""version"": 1, ""connections"": [
          { ""messages"": [
            { ""from"": ""server"", ""text"": ""220 ready"" },
            { ""from"": ""client"", ""text"": ""NEXT"" }, { ""from"": ""server"", ""text"": ""1"" },
            { ""from"": ""client"", ""text"": ""BIN"" }, { ""from"": ""server"", ""base64"": ""AAEC/w=="" } ] },
          { ""messages"": [
            { ""from"": ""server"", ""text"": ""220 ready"" },
            { ""from"": ""client"", ""text"": ""NEXT"" }, { ""from"": ""server"", ""text"": ""2"" },
            { ""from"": ""client"", ""text"": ""QUIT"" }, { ""from"": ""server"", ""closed"": true } ] } ] }");

        [Fact]
        public void ToConfigurationJson_Should_Write_The_Rules_Replay_Would_Add()
        {
            var json = Converted().ToConfigurationJson();

            Assert.Equal("{\n  \"version\": 1,\n  \"onConnect\": { \"reply\": \"220 ready\" },\n  \"rules\": [\n" +
                "    { \"request\": \"NEXT\", \"replies\": [ { \"reply\": \"1\" }, { \"reply\": \"2\" } ] },\n" +
                "    { \"request\": \"BIN\", \"reply\": { \"base64\": \"AAEC/w==\" } },\n" +
                "    { \"request\": \"QUIT\", \"disconnect\": true }\n  ]\n}", json);
            MockServer.ValidateJson(json);
        }

        [Theory]
        [InlineData("delimiter", "\"server\": { \"framing\": { \"type\": \"delimiter\", \"delimiter\": \"\\n\" } }")]
        [InlineData("prefix", "\"framing\": { \"type\": \"lengthPrefix\", \"prefixLength\": 2, \"bigEndian\": false, \"includesPrefix\": false }")]
        [InlineData("stx", "\"framing\": { \"type\": \"stxEtx\" }")]
        public void ToConfigurationJson_Should_Write_The_Framing(string kind, string expected)
        {
            var framing = kind == "delimiter" ? MessageFraming.Delimiter("\n") : kind == "prefix" ? MessageFraming.LengthPrefix(2, false) : MessageFraming.StxEtx;

            var json = Converted().ToConfigurationJson(framing);

            Assert.Contains(expected, json);
            MockServer.ValidateJson(json);
        }

        [Fact]
        public void ToConfigurationJson_Should_Reject_A_Framing_The_File_Cannot_Express()
        {
            Assert.Throws<ArgumentException>(() => Converted().ToConfigurationJson(new CustomFraming()));
        }

        [Fact]
        public void ToConfigurationJson_Should_Reject_Several_Messages_For_One_Request_With_A_Length_Prefix()
        {
            var recording = Recording.Parse("{\"version\":1,\"connections\":[{\"messages\":[{\"from\":\"client\",\"text\":\"LIST\"},{\"from\":\"server\",\"text\":\"a\"},{\"from\":\"server\",\"text\":\"b\"}]}]}");

            var exception = Assert.Throws<ArgumentException>(() => recording.ToConfigurationJson(MessageFraming.LengthPrefix(1)));
            Assert.Contains("LIST", exception.Message);
            Assert.Contains("\"reply\"", recording.ToConfigurationJson());
        }

        private sealed class CustomFraming : IMessageFraming
        {
            public IReadOnlyList<byte[]> Decode(ReadOnlySpan<byte> data, bool endOfBurst, out int consumed)
            {
                consumed = 0;
                return Array.Empty<byte[]>();
            }

            public byte[] Encode(byte[] response) => response;
        }
    }
}
