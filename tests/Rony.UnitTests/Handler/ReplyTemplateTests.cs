using Rony.Net;
using System;
using System.Text.RegularExpressions;
using Xunit;

namespace Rony.Tests.Handler
{
    public class ReplyTemplateTests
    {
        // Single quotes keep the JSON readable in C#.
        private static string Config(string rule) => ("{ 'version': 1, 'rules': [ { " + rule + " } ] }").Replace('\'', '"');

        [Theory]
        [InlineData("'request': 'A', 'template': true, 'reply': '{{{{x}} {{request}}'", "A", "{{x}} A")]
        [InlineData("'request': 'A!', 'template': true, 'reply': '{{requestHex}}'", "A!", "4121")]
        [InlineData("'match': '^(\\\\w+)$', 'template': true, 'reply': '$1 {{request}} $1'", "hi", "hi hi hi")]
        [InlineData("'match': '^(.*)$', 'template': true, 'reply': '{{request}}|$1'", "{{now}}", "{{now}}|{{now}}")]
        [InlineData("'request': 'A', 'template': true, 'reply': '{{counter}}{{counter}}'", "A", "11")]
        [InlineData("'request': 'A', 'reply': '{{now}}'", "A", "{{now}}")]
        [InlineData("'request': 'A', 'template': false, 'reply': '{{now}}'", "A", "{{now}}")]
        public void Reply_Should_Fill_Placeholders_Without_Rescanning_Substituted_Text(string rule, string request, string expected)
        {
            using var server = MockServer.FromJson(Config(rule));

            Assert.Equal(expected, server.Mock.Match(request).GetString());
        }

        [Fact]
        public void Template_Should_Count_Per_Response_And_Produce_Formatted_Values()
        {
            using var server = MockServer.FromJson(
                Config("'request': 'A', 'template': true, 'reply': '{{counter}} {{now}} {{unixMs}} {{guid}} {{random:-3:3}} {{now:HHmm}}'"));

            Assert.Matches(new Regex(@"^1 \d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z \d{13} [0-9a-f-]{36} -?[0-3] \d{4}$"), server.Mock.Match("A").GetString());
            Assert.StartsWith("2 ", server.Mock.Match("A").GetString());
        }

        [Theory]
        [InlineData("'template': true, 'noReply': true")]
        [InlineData("'template': true, 'reply': { 'base64': 'AQID' }")]
        [InlineData("'template': 1, 'reply': 'x'")]
        [InlineData("'template': true, 'reply': '{{nope}}'")]
        [InlineData("'template': true, 'reply': 'a {{now'")]
        [InlineData("'template': true, 'reply': '{{random:5:1}}'")]
        [InlineData("'template': true, 'reply': '{{random:a:1}}'")]
        [InlineData("'template': true, 'reply': '{{now:%}}'")]
        [InlineData("'template': true, 'reply': '{{now:}}'")]
        public void Invalid_Templates_Should_Be_Reported_At_Load(string response)
        {
            var exception = Assert.Throws<FormatException>(() => MockServer.ValidateJson(Config("'request': 'A', " + response)));

            Assert.StartsWith("rules[0].", exception.Message);
        }
    }
}
