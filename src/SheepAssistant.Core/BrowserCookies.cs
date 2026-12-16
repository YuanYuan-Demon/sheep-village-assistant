using System.Net;
namespace SheepAssistant.Core;

public static class BrowserCookies
{
    public static readonly Uri Forum = new("https://www.tdsheepvillage.com/forum.php");
    static readonly HashSet<string> Domains = new(StringComparer.OrdinalIgnoreCase)
    { "tdsheepvillage.com", "www.tdsheepvillage.com", "tdsheep.tdsheepvillage.com" };
    public static bool IsAllowedPage(Uri? uri) => uri is { IsAbsoluteUri: true } && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
        (uri.Host.Equals(Forum.Host,StringComparison.OrdinalIgnoreCase) || uri.Host.Equals(GatewayConfig.Game.Host,StringComparison.OrdinalIgnoreCase));
    public static CookieContainer Import(IEnumerable<Cookie> source)
    {
        var container = new CookieContainer(300, 100, 8192);
        foreach (var cookie in source)
        {
            if (cookie.Expired || !Domains.Contains(cookie.Domain.TrimStart('.')) || !cookie.Path.StartsWith('/')) continue;
            // Retain the original path/domain and security flags. Never broaden cookie scope.
            try { container.Add(cookie); }
            catch (CookieException) { throw new InvalidDataException("浏览器会话含不兼容的 Cookie，请改用账号密码登录"); }
        }
        return container;
    }
}
