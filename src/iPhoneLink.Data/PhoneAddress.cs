using System.Globalization;
using PhoneNumbers;

namespace iPhoneLink.Data;

/// <summary>Turns the different spellings of a number into one key, so they land in the same conversation.</summary>
public static class PhoneAddress
{
    public static string Normalize(string address, string? region = null)
    {
        address = address.Trim();
        if (address.Contains('@')) return address.ToLowerInvariant();
        if (address.Any(char.IsLetter)) return address; // named sender such as a parcel service
        var util = PhoneNumberUtil.GetInstance();
        try
        {
            var number = util.Parse(address, region ?? RegionInfo.CurrentRegion.TwoLetterISORegionName);
            if (util.IsValidNumber(number)) return util.Format(number, PhoneNumberFormat.E164);
        }
        catch (NumberParseException) { }
        return string.Concat(address.Where(c => char.IsAsciiDigit(c) || c == '+')) is { Length: > 0 } digits ? digits : address;
    }

    /// <summary>The most common country among international numbers; more reliable than the PC's region setting.</summary>
    public static string? GuessRegion(IEnumerable<string> numbers)
    {
        var util = PhoneNumberUtil.GetInstance();
        return numbers.Where(n => n.TrimStart().StartsWith('+')).Select(n =>
        {
            try { return util.GetRegionCodeForNumber(util.Parse(n, null)); }
            catch (NumberParseException) { return null; }
        }).Where(r => r is not null).GroupBy(r => r).MaxBy(g => g.Count())?.Key;
    }

    /// <summary>Named senders have no number to reply to.</summary>
    public static bool CanReply(string address) =>
        address.Contains('@') || (address.Any(char.IsAsciiDigit) && !address.Any(char.IsLetter));
}
