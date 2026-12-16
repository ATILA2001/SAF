using System.Text.RegularExpressions;

namespace SAF.Security;

internal static class LocalReturnUrl
{
    private const StringComparison PathComparison = StringComparison.OrdinalIgnoreCase;

    public static string Resolve(string? input, string baseUri)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
            || input.Contains('\\') || input.Contains('#') || Regex.IsMatch(input, "%(?![0-9a-fA-F]{2})"))
            return baseUri;

        var app = new Uri(baseUri);
        var appBase = app.AbsolutePath.TrimEnd('/');
        var queryIndex = input.IndexOf('?');
        var path = queryIndex < 0 ? input : input[..queryIndex];
        var query = queryIndex < 0 ? "" : input[queryIndex..];

        if (path.StartsWith("https://", PathComparison) || path.StartsWith("http://", PathComparison))
        {
            if (!Uri.TryCreate(input, UriKind.Absolute, out var absolute) || absolute.UserInfo.Length != 0
                || !string.Equals(absolute.Scheme, app.Scheme, PathComparison)
                || !string.Equals(absolute.IdnHost, app.IdnHost, PathComparison)
                || absolute.Port != app.Port)
                return baseUri;

            // Validar antes de que Uri colapse posibles segmentos ambiguos.
            var pathStart = path.IndexOf('/', path.IndexOf("://", StringComparison.Ordinal) + 3);
            path = pathStart < 0 ? "/" : path[pathStart..];
        }
        else if (!path.StartsWith('/'))
        {
            path = appBase + "/" + (path.StartsWith("~/", StringComparison.Ordinal) ? path[2..] : path);
        }

        var destination = path + query;
        if (!Uri.IsWellFormedUriString(destination, UriKind.Relative) || path.Contains("%2f", PathComparison))
            return baseUri;

        var decodedPath = Uri.UnescapeDataString(path);
        var decodedBase = Uri.UnescapeDataString(appBase);
        if (IsAmbiguousPath(decodedPath) || !IsAtOrBelow(decodedPath, decodedBase)
            || IsAtOrBelow(decodedPath, decodedBase + "/Account/Login")
            || IsAtOrBelow(decodedPath, decodedBase + "/Account/Logout"))
            return baseUri;

        // La autoridad sale de la URL propia; se conserva la query recibida sin reescribirla.
        return app.GetLeftPart(UriPartial.Authority) + destination;
    }

    private static bool IsAmbiguousPath(string path) =>
        path.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
        || path.IndexOfAny(['\\', '%', '#', '?', ':', ';']) >= 0
        || path.Contains("//", StringComparison.Ordinal)
        || path.Split('/').Any(segment => segment.EndsWith('.'));

    private static bool IsAtOrBelow(string path, string prefix) =>
        path.Equals(prefix, PathComparison) || path.StartsWith(prefix + "/", PathComparison);
}
