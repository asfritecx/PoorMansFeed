using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace PoorMansFeed.Core;

/// <summary>The one reader of a SAS query, shared by the ModSecurity location and the Blob Storage links.</summary>
internal static partial class SasQuery
{
    // sig as a whole run of ASCII letters in a decoded name, so a garbled sig such as "sig%20" or "x?sig" still counts
    [GeneratedRegex("(?<![A-Za-z])[Ss][Ii][Gg](?![A-Za-z])", RegexOptions.CultureInvariant)]
    internal static partial Regex SigPartPattern();

    // Microsoft's documented se forms, for ske too. An offset may reach 23:59, beyond DateTimeOffset's range, so it is
    // read by hand
    [GeneratedRegex(@"^(?<year>[0-9]{4})-(?<month>[0-9]{2})-(?<day>[0-9]{2})"
                    + @"(?:T(?<hour>[0-9]{2}):(?<minute>[0-9]{2})"
                    + @"(?::(?<second>[0-9]{2})(?:\.(?<fraction>[0-9]{1,7}))?)?"
                    + @"(?:Z|(?<sign>[+-])(?<offsetHour>[0-9]{2}):(?<offsetMinute>[0-9]{2})))?\z",
                    RegexOptions.CultureInvariant)]
    private static partial Regex ExpiryPattern();

    internal readonly record struct Parameter(string Written, string Name, string WrittenValue, string Value)
    {
        // The generated text form would print the value, and one parameter is the sig
        public override string ToString() => Written;
    }

    internal static List<Parameter> Parameters(string query) =>
        query.Split('&').Select(parameter =>
        {
            int equals = parameter.IndexOf('=');
            string written = equals < 0 ? parameter : parameter[..equals];
            string value = equals < 0 ? "" : parameter[(equals + 1)..];
            return new Parameter(written, Decode(written), value, Decode(value));
        }).ToList();

    internal static bool HasSig(List<Parameter> parameters) =>
        parameters.Any(parameter => SigPartPattern().IsMatch(parameter.Name));

    // Azure's SAS names are all lowercase letters, so any other name is a garbled or hand-edited link, or a decoy a
    // server reading names another way could take for sp or sr
    internal static bool NamesArePlain(List<Parameter> parameters) =>
        parameters.All(parameter => parameter.Written.Length > 0 && parameter.Written.All(char.IsAsciiLetterLower));

    // Read only once every name has passed as plain lowercase letters, so a name is exactly its written text
    internal static List<Parameter> Named(List<Parameter> parameters, string name) =>
        parameters.Where(parameter => parameter.Written == name).ToList();

    internal static List<string> Values(List<Parameter> parameters, string name) =>
        Named(parameters, name).Select(parameter => parameter.Value).ToList();

    // A blank si can't name a stored policy, and a user delegation SAS (skoid, ske) can't use one, so neither holds the
    // rights or the expiry; the delegation key's expiry is then read as always
    internal static bool NamesPolicy(List<Parameter> parameters) =>
        Named(parameters, "si") is [{ Value: var policy }] && !string.IsNullOrWhiteSpace(policy)
        && Named(parameters, "skoid").Count == 0 && Named(parameters, "ske").Count == 0;

    // A user delegation SAS fails once its key expires, whatever its se says
    internal static bool TryReadExpiry(List<Parameter> parameters, out DateTimeOffset expiry, out bool hasTime)
    {
        if (!TryReadTime(parameters, "se", out expiry, out hasTime))
        {
            return false;
        }

        if (Named(parameters, "skoid").Count == 0 && Named(parameters, "ske").Count == 0)
        {
            return true;
        }

        if (!TryReadTime(parameters, "ske", out DateTimeOffset keyExpiry, out bool keyHasTime))
        {
            (expiry, hasTime) = (default, false);
            return false;
        }

        if (keyExpiry < expiry)
        {
            (expiry, hasTime) = (keyExpiry, keyHasTime);
        }

        return true;
    }

    // Each %XX becomes the one character of that byte. + is kept: in sp or sr it is refused either way, and an expiry
    // is refused on its written value first
    internal static string Decode(string text)
    {
        var builder = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '%' && i + 2 < text.Length
                && byte.TryParse(text.AsSpan(i + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture,
                                 out byte value))
            {
                builder.Append((char)value);
                i += 2;
            }
            else
            {
                builder.Append(text[i]);
            }
        }

        return builder.ToString();
    }

    private static bool TryReadTime(List<Parameter> parameters, string name, out DateTimeOffset time, out bool hasTime)
    {
        time = default;
        hasTime = false;
        List<Parameter> found = Named(parameters, name);
        // A form decoder reads a + in a query as a space, so only %2B is taken as an offset's sign
        Match match = found.Count == 1 && !found[0].WrittenValue.Contains('+')
            ? ExpiryPattern().Match(found[0].Value)
            : Match.Empty;
        if (!match.Success)
        {
            return false;
        }

        int year = Number(match, "year"), month = Number(match, "month"), day = Number(match, "day");
        int hour = Number(match, "hour"), minute = Number(match, "minute"), second = Number(match, "second");
        int offsetHour = Number(match, "offsetHour"), offsetMinute = Number(match, "offsetMinute");
        if (year < 1 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)
            || hour > 23 || minute > 59 || second > 59 || offsetHour > 23 || offsetMinute > 59)
        {
            return false;
        }

        // Seven decimals are ticks; an offset is the local time's lead on UTC, as ISO 8601 has it
        int fraction = match.Groups["fraction"].Success ? int.Parse(match.Groups["fraction"].Value.PadRight(7, '0'),
                                                                    CultureInfo.InvariantCulture) : 0;
        long offset = (offsetHour * 60L + offsetMinute) * TimeSpan.TicksPerMinute;
        long ticks = new DateTime(year, month, day, hour, minute, second).Ticks + fraction
                     - (match.Groups["sign"].Value == "-" ? -offset : offset);
        if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
        {
            return false;
        }

        time = new DateTimeOffset(ticks, TimeSpan.Zero);
        hasTime = match.Groups["hour"].Success;
        return true;
    }

    private static int Number(Match match, string group) =>
        match.Groups[group].Success ? int.Parse(match.Groups[group].ValueSpan, CultureInfo.InvariantCulture) : 0;
}
