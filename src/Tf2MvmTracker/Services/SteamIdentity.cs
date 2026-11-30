using System.Globalization;

namespace Tf2MvmTracker.Services;

public static class SteamIdentity
{
    public const long BaseId = 76561197960265728L;

    public static long? FromAccountId(string value) =>
        uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var accountId) &&
        accountId > 0 ? BaseId + accountId : null;

    internal static long? FromSteam2AccountNumber(string value, bool odd)
    {
        if (!uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
            number > uint.MaxValue / 2)
            return null;

        var accountId = 2 * number + (odd ? 1u : 0u);
        return accountId > 0 ? BaseId + accountId : null;
    }

    public static long? ParseSteamId64(string value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
        IsIndividualSteamId64(id) ? id : null;

    internal static bool IsIndividualSteamId64(long id) => id > BaseId && id <= BaseId + uint.MaxValue;
}
