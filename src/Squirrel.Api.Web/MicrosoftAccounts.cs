using System.Text.RegularExpressions;
using Microsoft.IdentityModel.Tokens;

namespace Squirrel.Api.Web;

/// <summary>Which accounts sign in with Microsoft: <c>Auth:Microsoft:Accounts</c> (capture contract v30, "Microsoft accounts").</summary>
public static partial class MicrosoftAccounts
{
    public const string All = "all";
    public const string Personal = "personal";

    /// <summary>The tenant of all personal Microsoft accounts.</summary>
    public const string PersonalTenant = "9188040d-6c67-4c5b-b112-36a304b66dad";

    private const string Key = "Auth:Microsoft:Accounts";
    private const string Host = "https://login.microsoftonline.com/";

    public static string Authority(bool personalOnly) => Host + Segment(personalOnly) + "/v2.0";

    public static string TokenEndpoint(bool personalOnly) => Host + Segment(personalOnly) + "/oauth2/v2.0/token";

    /// <summary>True for <c>personal</c>, false for <c>all</c> and no value. Another value stops the start.</summary>
    public static bool PersonalOnly(IConfiguration config) => config[Key] switch
    {
        null or "" or All => false,
        Personal => true,
        var value => throw new InvalidOperationException(
            $"{Key} is \"{value}\". Use {All} (personal and work accounts) or {Personal} (only personal accounts)."),
    };

    public static string ValidatePersonalIssuer(string issuer, SecurityToken token, TokenValidationParameters parameters) =>
        issuer == Host + PersonalTenant + "/v2.0"
            ? issuer
            : throw new SecurityTokenInvalidIssuerException("Only personal Microsoft accounts can sign in.") { InvalidIssuer = issuer };

    /// <summary>
    /// The code of Microsoft in <paramref name="failure"/>, and the value to choose when the code says that the app does not
    /// accept the configured one; else no value.
    /// </summary>
    public static (string? Code, string? Choose) Refusal(Exception? failure, bool personalOnly)
    {
        var text = failure?.ToString() ?? "";
        var code = ErrorCode().Match(text) is { Success: true } match ? match.Value : null;
        var forConsumersOnly = code is "AADSTS9002346" or "AADSTS9002331";
        var notForConsumers = code is "AADSTS9002332" || text.Contains("not enabled for consumers", StringComparison.OrdinalIgnoreCase);
        var choose = personalOnly ? notForConsumers ? All : null : forConsumersOnly ? Personal : null;
        return (code ?? (notForConsumers ? "unauthorized_client" : null), choose);
    }

    private static string Segment(bool personalOnly) => personalOnly ? "consumers" : "common";

    [GeneratedRegex(@"AADSTS\d{1,10}")]
    private static partial Regex ErrorCode();
}
