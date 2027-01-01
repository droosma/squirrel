using System.Globalization;
using System.Numerics;

namespace Squirrel.Core;

/// <summary>The one <c>pageSize</c> rule of the list routes (GET /api/captures, /api/queue and /api/asks).</summary>
public static class PageSize
{
    /// <summary>
    /// Reads <c>pageSize</c> from the query string. Absent or empty gives <paramref name="defaultSize"/>; a positive whole number above
    /// <paramref name="maxSize"/>, however large, is capped. Any other value gives null and the <c>invalid-page-size</c> error.
    /// </summary>
    public static int? Parse(Func<string, IReadOnlyList<string>> values, int defaultSize, int maxSize, out ErrorResponse? error,
        string name = "pageSize", string code = "invalid-page-size")
    {
        error = null;
        if (values(name).FirstOrDefault() is not { Length: > 0 } value)
        {
            return defaultSize;
        }

        // Digits only; BigInteger so that a huge number is capped, not refused.
        if (BigInteger.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 1)
        {
            return (int)BigInteger.Min(number, maxSize);
        }

        error = new ErrorResponse(code, $"{name} must be a whole number from 1 to {maxSize}.");
        return null;
    }
}
