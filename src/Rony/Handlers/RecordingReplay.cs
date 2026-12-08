using Rony.Helpers;
using Rony.Interfaces;
using Rony.Listeners;
using Rony.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Rony.Handlers
{
    /// <summary>Turns a <see cref="Recording"/> into rules of a <see cref="RequestHandler"/>, or into a configuration file.</summary>
    internal static class RecordingReplay
    {
        /// <summary>What the server did after one client message (or on connect): the payloads it sent, and whether it closed the connection.</summary>
        private sealed class Reaction
        {
            public Reaction(List<byte[]> payloads, bool disconnect)
            {
                Payloads = payloads;
                Disconnect = disconnect;
            }

            public List<byte[]> Payloads { get; }
            public bool Disconnect { get; }

            public bool SameAs(Reaction other) =>
                other != null && Disconnect == other.Disconnect && Payloads.Count == other.Payloads.Count
                && Payloads.Zip(other.Payloads, (a, b) => ByteArrayComparer.Instance.Equals(a, b)).All(equal => equal);
        }

        /// <summary>The reactions of the recorded server, grouped the way both <see cref="Apply"/> and <see cref="ToConfigurationJson"/> use them.</summary>
        private static void Plan(Recording recording, out List<Reaction> greetings, out List<KeyValuePair<byte[], List<Reaction>>> exchanges)
        {
            var all = new List<Reaction>();
            var requests = new List<byte[]>();
            var reactions = new Dictionary<byte[], List<Reaction>>(ByteArrayComparer.Instance);

            foreach (var connection in recording.Connections)
            {
                var messages = connection.Messages;
                var serverClosed = messages.Count > 0 && messages[messages.Count - 1].IsClose && messages[messages.Count - 1].Source == RecordedSource.Server;
                var isRequest = new Func<RecordedMessage, bool>(m => m.Source == RecordedSource.Client && !m.IsClose);

                var index = 0;
                var payloads = new List<byte[]>();
                for (; index < messages.Count && !isRequest(messages[index]); index++)
                    AddPayload(payloads, messages[index]);

                if (payloads.Count > 0)
                    all.Add(new Reaction(payloads, serverClosed && index == messages.Count));

                while (index < messages.Count)
                {
                    var request = messages[index++].Body;
                    payloads = new List<byte[]>();
                    for (; index < messages.Count && !isRequest(messages[index]); index++)
                        AddPayload(payloads, messages[index]);

                    // An empty request would match every request.
                    if (request.Length == 0) continue;
                    if (!reactions.TryGetValue(request, out var list))
                    {
                        reactions[request] = list = new List<Reaction>();
                        requests.Add(request);
                    }
                    list.Add(new Reaction(payloads, serverClosed && index == messages.Count));
                }
            }

            // Same rule as for requests: identical greetings need one step only.
            greetings = all.All(g => g.SameAs(all[0])) ? all.Take(1).ToList() : all;

            exchanges = new List<KeyValuePair<byte[], List<Reaction>>>();
            foreach (var request in requests)
            {
                var list = reactions[request];
                // Identical reactions need one step only.
                if (list.All(r => r.SameAs(list[0]))) list = list.Take(1).ToList();
                exchanges.Add(new KeyValuePair<byte[], List<Reaction>>(request, list));
            }
        }

        // frame: frames a payload the way the listener sends it; used for the second and later payloads of a reaction.
        public static void Apply(RequestHandler mock, Recording recording, Func<byte[], byte[]> frame)
        {
            Plan(recording, out var greetings, out var exchanges);

            ResponseBuilder greeting = null;
            foreach (var reaction in greetings)
                greeting = Add(greeting == null ? mock.OnConnect() : null, greeting, reaction, frame, greeting == null);

            foreach (var exchange in exchanges)
            {
                ResponseBuilder builder = null;
                foreach (var reaction in exchange.Value)
                    builder = Add(builder == null ? mock.Send(exchange.Key) : null, builder, reaction, frame, builder == null);
            }
        }

        /// <summary>The recording as a configuration (format version 1) with the rules <see cref="Apply"/> adds; the configuration's listener frames the replies.</summary>
        public static string ToConfigurationJson(Recording recording, IMessageFraming framing)
        {
            string framingJson = null;
            var leading = 0;
            var trailing = 0;
            if (framing != null)
            {
                framingJson = MessageFraming.DescribeForConfiguration(framing, Body);
                if (framingJson == null)
                    throw new ArgumentException("Only the built-in framings none, delimiter, length prefix, fixed length and start/end can be written to a configuration file.", nameof(framing));
                // Length prefix and fixed length cannot join several messages into one reply: leading -1 makes a reaction with several fail below.
                if (!MessageFraming.TryGetJoinOverhead(framing, out leading, out trailing)) leading = -1;
            }

            Plan(recording, out var greetings, out var exchanges);
            var frame = framing == null ? (Func<byte[], byte[]>)(payload => payload) : framing.Encode;
            Func<Reaction, string, string> fields = (reaction, what) => Fields(reaction, frame, leading, trailing, what, framing);

            var json = new StringBuilder("{\n  \"version\": 1");
            if (framingJson != null) json.Append(",\n  \"server\": { \"framing\": ").Append(framingJson).Append(" }");
            if (greetings.Count > 0) json.Append(",\n  \"onConnect\": { ").Append(Responses(greetings, fields, "the greeting")).Append(" }");
            json.Append(",\n  \"rules\": [");
            for (var i = 0; i < exchanges.Count; i++)
                json.Append(i == 0 ? "\n    { " : ",\n    { ").Append("\"request\": ").Append(Body(exchanges[i].Key)).Append(", ")
                    .Append(Responses(exchanges[i].Value, fields, "the request " + JsonParser.Quote(Recording.TryGetText(exchanges[i].Key, out var text) ? text : Convert.ToBase64String(exchanges[i].Key)))).Append(" }");
            return json.Append(exchanges.Count == 0 ? "]\n}" : "\n  ]\n}").ToString();
        }

        /// <summary>A body as a JSON string when it is text, otherwise as an object with base64.</summary>
        private static string Body(byte[] bytes) =>
            Recording.TryGetText(bytes, out var text) ? JsonParser.Quote(text) : "{ \"base64\": \"" + Convert.ToBase64String(bytes) + "\" }";

        /// <summary>The response fields of one reaction, or a <c>replies</c> array for several.</summary>
        private static string Responses(List<Reaction> reactions, Func<Reaction, string, string> fields, string what)
        {
            var all = reactions.Select(r => fields(r, what)).ToList();
            return all.Count == 1 ? all[0] : "\"replies\": [ " + string.Join(", ", all.Select(f => "{ " + f + " }")) + " ]";
        }

        private static string Fields(Reaction reaction, Func<byte[], byte[]> frame, int leading, int trailing, string what, IMessageFraming framing)
        {
            if (reaction.Payloads.Count == 0) return reaction.Disconnect ? "\"disconnect\": true" : "\"noReply\": true";

            byte[] reply;
            if (reaction.Payloads.Count == 1) reply = reaction.Payloads[0];
            else
            {
                if (leading < 0)
                    throw new ArgumentException($"{char.ToUpperInvariant(what[0])}{what.Substring(1)} got several server messages, which one reply cannot express with a length prefix or fixed length framing: it frames a whole reply as one message. Use another framing or record one message per request.", nameof(framing));
                // The listener frames the reply once, so write what it turns into Replay's frame(p0) + frame(p1) + ...
                var framed = reaction.Payloads.SelectMany(frame).ToArray();
                reply = framed.Skip(leading).Take(framed.Length - leading - trailing).ToArray();
            }

            return "\"reply\": " + Body(reply) + (reaction.Disconnect ? ", \"disconnect\": true" : "");
        }

        private static void AddPayload(List<byte[]> payloads, RecordedMessage message)
        {
            if (message.Source == RecordedSource.Server && !message.IsClose && message.Body.Length > 0)
                payloads.Add(message.Body);
        }

        /// <summary>Adds the first step through <paramref name="handler"/>, later ones with <c>Then...</c> on <paramref name="builder"/>.</summary>
        private static ResponseBuilder Add(RequestHandler handler, ResponseBuilder builder, Reaction reaction, Func<byte[], byte[]> frame, bool first)
        {
            if (reaction.Payloads.Count == 0)
                return first
                    ? (reaction.Disconnect ? handler.Disconnect() : handler.NoReply())
                    : (reaction.Disconnect ? builder.ThenDisconnect() : builder.ThenNoReply());

            builder = first ? handler.Receive(reaction.Payloads[0]) : builder.Then(reaction.Payloads[0]);
            if (reaction.Payloads.Count > 1)
                builder.AppendFrames(reaction.Payloads.Skip(1).ToList(), frame);
            return reaction.Disconnect ? builder.AndDisconnect() : builder;
        }
    }
}
