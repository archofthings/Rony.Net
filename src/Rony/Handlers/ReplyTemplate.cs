using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Rony.Handlers
{
    /// <summary>A reply text with <c>{{placeholders}}</c> (configuration files, <c>"template": true</c>), parsed once.</summary>
    internal sealed class ReplyTemplate
    {
        private static readonly Random SharedRandom = new Random();
        private static readonly DateTime SampleDate = new DateTime(2000, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        // A part is a literal (Name null) or a placeholder. Literals get the capture-group substitution; output is never re-scanned.
        private readonly List<(string Literal, string Name, string Arg, long Min, long Max)> _parts =
            new List<(string, string, string, long, long)>();
        private long _counter;
        private bool _hasCounter;

        private ReplyTemplate()
        {
        }

        /// <summary>Parses <paramref name="text"/>; throws <see cref="FormatException"/> naming the problem.</summary>
        public static ReplyTemplate Parse(string text)
        {
            var template = new ReplyTemplate();
            var literal = new StringBuilder();
            var i = 0;
            while (i < text.Length)
            {
                if (string.CompareOrdinal(text, i, "{{{{", 0, 4) == 0)
                {
                    literal.Append("{{");
                    i += 4;
                }
                else if (string.CompareOrdinal(text, i, "{{", 0, 2) == 0)
                {
                    var end = text.IndexOf("}}", i + 2, StringComparison.Ordinal);
                    if (end < 0) throw new FormatException("has \"{{\" without \"}}\"");
                    if (literal.Length > 0) template._parts.Add((literal.ToString(), null, null, 0, 0));
                    literal.Clear();
                    template.AddPlaceholder(text.Substring(i + 2, end - i - 2));
                    i = end + 2;
                }
                else
                {
                    literal.Append(text[i++]);
                }
            }
            if (literal.Length > 0) template._parts.Add((literal.ToString(), null, null, 0, 0));
            return template;
        }

        private void AddPlaceholder(string placeholder)
        {
            var colon = placeholder.IndexOf(':');
            var name = colon < 0 ? placeholder : placeholder.Substring(0, colon);
            var arg = colon < 0 ? null : placeholder.Substring(colon + 1);
            long min = 0, max = 0;
            switch (name)
            {
                case "now" when arg != null:
                    try
                    {
                        if (arg.Length == 0) throw new FormatException();
                        SampleDate.ToString(arg, CultureInfo.InvariantCulture);
                    }
                    catch (FormatException)
                    {
                        throw new FormatException($"has an invalid time format in \"{{{{{placeholder}}}}}\"");
                    }
                    break;
                case "now":
                case "unixMs":
                case "counter":
                case "guid":
                case "request":
                case "requestHex":
                    _hasCounter |= name == "counter";
                    if (arg != null) throw new FormatException($"has an unknown placeholder \"{{{{{placeholder}}}}}\"");
                    break;
                case "random":
                    var limits = arg?.Split(':');
                    if (limits == null || limits.Length != 2
                        || !long.TryParse(limits[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out min)
                        || !long.TryParse(limits[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out max))
                        throw new FormatException($"needs two integers in \"{{{{{placeholder}}}}}\" (random:MIN:MAX)");
                    if (min > max) throw new FormatException($"has MIN greater than MAX in \"{{{{{placeholder}}}}}\"");
                    break;
                default:
                    throw new FormatException($"has an unknown placeholder \"{{{{{placeholder}}}}}\"");
            }
            _parts.Add((null, name, arg, min, max));
        }

        /// <summary>Produces the reply; <paramref name="match"/> (may be null) supplies the capture groups.</summary>
        public string Render(Match match, byte[] request)
        {
            var result = new StringBuilder();
            var counter = _hasCounter ? Interlocked.Increment(ref _counter) : 0;
            foreach (var part in _parts)
            {
                switch (part.Name)
                {
                    case null: result.Append(match == null ? part.Literal : match.Result(part.Literal)); break;
                    case "now": result.Append(DateTime.UtcNow.ToString(part.Arg ?? "yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)); break;
                    case "unixMs": result.Append(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()); break;
                    case "counter": result.Append(counter); break;
                    case "guid": result.Append(Guid.NewGuid().ToString("D")); break;
                    case "request": result.Append(Encoding.UTF8.GetString(request)); break;
                    case "requestHex": foreach (var b in request) result.Append(b.ToString("X2", CultureInfo.InvariantCulture)); break;
                    default: result.Append(NextRandom(part.Min, part.Max)); break;
                }
            }
            return result.ToString();
        }

        private static long NextRandom(long min, long max)
        {
            lock (SharedRandom)
            {
                // shortcut: modulo bias is fine for test data.
                var range = unchecked((ulong)(max - min) + 1);
                var buffer = new byte[8];
                SharedRandom.NextBytes(buffer);
                var value = BitConverter.ToUInt64(buffer, 0);
                return range == 0 ? unchecked((long)value) : unchecked(min + (long)(value % range));
            }
        }
    }
}
