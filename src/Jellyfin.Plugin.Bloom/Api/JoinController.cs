using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using Jellyfin.Plugin.Bloom.Crypto;
using Jellyfin.Plugin.Bloom.Models;
using Jellyfin.Plugin.Bloom.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Bloom.Api;

/// <summary>
/// The page an invite link opens. Public: the token in the link is the secret. It tells the invited friend who
/// invites them and what they share, asks for the address of their Jellyfin, checks from their browser that Bloom
/// is there and knows links, then opens Bloom's settings page on their server with the invite filled in.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("Bloom/Join")]
public partial class JoinController : ControllerBase
{
    private const string MoviesIcon = "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\" stroke-linecap=\"round\" stroke-linejoin=\"round\" aria-hidden=\"true\"><rect x=\"3\" y=\"3\" width=\"18\" height=\"18\" rx=\"2\"/><path d=\"M7 3v18M17 3v18M3 7.5h4M3 12h18M3 16.5h4M17 7.5h4M17 16.5h4\"/></svg>";
    private const string ShowsIcon = "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\" stroke-linecap=\"round\" stroke-linejoin=\"round\" aria-hidden=\"true\"><rect x=\"2\" y=\"7\" width=\"20\" height=\"14\" rx=\"2\"/><path d=\"m17 2-5 5-5-5\"/></svg>";
    private const string MixedIcon = "<svg viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\" stroke-linecap=\"round\" stroke-linejoin=\"round\" aria-hidden=\"true\"><path d=\"m12 2 10 5-10 5L2 7z\"/><path d=\"m2 12 10 5 10-5M2 17l10 5 10-5\"/></svg>";

    // Escapes what HTML needs (<, >, &, quotes), and keeps accents as they are.
    private static readonly HtmlEncoder Html = HtmlEncoder.Create(UnicodeRanges.All);

    private static readonly Lazy<string> Template = new(() => ReadResource("join.html"));

    // The page's one script and one style, allowed by their hash; computed from the template they are served from.
    private static readonly Lazy<string> Csp = new(() =>
        "default-src 'none'; "
        + $"script-src '{CspHash(ScriptRegex().Match(Template.Value).Groups[1].Value)}'; "
        + $"style-src '{CspHash(StyleRegex().Match(Template.Value).Groups[1].Value)}'; "
        + "connect-src http: https:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'");
    private static readonly Lazy<string> Icon = new(() => ReadResource("bloom-icon.svg").Trim()
        .Replace("<svg ", "<svg aria-hidden=\"true\" focusable=\"false\" ", StringComparison.Ordinal));

    private readonly PairingService _pairing;
    private readonly CatalogService _catalog;
    private readonly FederationStore _store;

    /// <summary>
    /// Initializes a new instance of the <see cref="JoinController"/> class.
    /// </summary>
    /// <param name="pairing">Pairing.</param>
    /// <param name="catalog">Catalogs.</param>
    /// <param name="store">Store.</param>
    public JoinController(PairingService pairing, CatalogService catalog, FederationStore store)
    {
        _pairing = pairing;
        _catalog = catalog;
        _store = store;
    }

    /// <summary>
    /// The page of an invite link, in the visitor's language (English unless their browser prefers French).
    /// </summary>
    /// <param name="code">Code, from the link.</param>
    /// <returns>HTML: the invite, or 404 with a page saying it is no longer valid.</returns>
    [HttpGet("{code}")]
    public ContentResult Page([FromRoute] string code)
    {
        var language = PreferredLanguage(Request);
        string T(string key, params object?[] args) => Text.GetIn(language, key, args);
        string Encoded(string key, params object?[] args) => Html.Encode(T(key, args));

        // The link (with its token) stays out of Referer headers, caches and search engines. Only the page's own
        // script and style run (CSP by hash: anything injected is refused), and nobody can frame it.
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers["X-Frame-Options"] = "DENY";
        Response.Headers.ContentSecurityPolicy = Csp.Value;

        var name = _store.GetDisplayName();
        var french = language?.StartsWith("fr", StringComparison.OrdinalIgnoreCase) ?? Text.IsFrench;
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Lang"] = french ? "fr" : "en",
            ["Icon"] = Icon.Value
        };

        // Our public URL makes the link handed on to the friend's server: never the Host header of this request.
        var url = PairingService.NormalizeUrl(_store.GetPublicUrl());
        if (url is null || _pairing.FindInvite(code) is not { } found)
        {
            values["PageTitle"] = Encoded("JoinGonePageTitle");
            values["GoneTitle"] = Encoded("JoinGoneTitle");
            values["GoneText"] = Encoded("JoinGoneText", name);
            values["Footer"] = Encoded("JoinFooter");
            return Result(StatusCodes.Status404NotFound, Fill(Keep(Template.Value, "gone"), values));
        }

        var expires = DateTime.SpecifyKind(found.Invite.ExpiresUtc, DateTimeKind.Utc);
        var culture = CultureInfo.GetCultureInfo(french ? "fr-FR" : "en-US");
        var date = $"<time datetime=\"{expires.ToString("o", CultureInfo.InvariantCulture)}\">"
            + Html.Encode(expires.ToString(french ? "d MMMM" : "MMMM d", culture)) + "</time>";

        values["PageTitle"] = Encoded("JoinPageTitle", name);
        values["Title"] = Encoded("JoinTitle", name);
        values["Lead"] = Encoded("JoinLead", name);
        values["SharesTitle"] = Encoded("JoinShares", name);
        values["Libraries"] = Libraries(_catalog.DescribeLibraries(found.Invite.SharedLibraryIds), Encoded("JoinSharesNothing", name));
        values["AddressLabel"] = Encoded("JoinAddressLabel");
        values["AddressPlaceholder"] = Encoded("JoinAddressPlaceholder");
        values["Continue"] = Encoded("JoinContinue");
        values["AdminHint"] = Encoded("JoinAdminHint");
        values["OldText"] = Encoded("JoinOldText");
        values["Legacy"] = Html.Encode(_pairing.LegacyCode(url, found.Token, expires));
        values["Copy"] = Encoded("JoinCopy");
        values["UnsureText"] = Encoded("JoinUnsureText");
        values["OpenAnyway"] = Encoded("JoinOpenAnyway");
        values["MissingTitle"] = Encoded("JoinMissingTitle");
        values["MissingStep1"] = Encoded("JoinMissingStep1");
        values["MissingStep2"] = Encoded("JoinMissingStep2");
        values["MissingStep3"] = Encoded("JoinMissingStep3");
        values["Expires"] = Encoded("JoinExpires", "@@DATE@@").Replace("@@DATE@@", date, StringComparison.Ordinal);
        values["PasteHint"] = Encoded("JoinPasteHint");

        // For the script. The default encoder escapes <, > and &: the JSON can't end the <script> element.
        values["Data"] = JsonSerializer.Serialize(new
        {
            lang = values["Lang"],
            link = url + FedProtocol.JoinPath + code,
            self = url,
            t = new
            {
                checking = T("JoinChecking"),
                redirecting = T("JoinRedirecting"),
                invalidAddress = T("JoinInvalidAddress"),
                ownServer = T("JoinOwnServer", name),
                oldTitle = T("JoinOldTitle", "{0}"),
                unsureTitle = T("JoinUnsureTitle", "{0}"),
                copy = T("JoinCopy"),
                copied = T("JoinCopied")
            }
        });

        return Result(StatusCodes.Status200OK, Fill(Keep(Template.Value, "valid"), values));
    }

    /// <summary>
    /// The language the visitor's browser prefers most, or null to follow the server's.
    /// </summary>
    /// <param name="request">Request.</param>
    /// <returns>Language tag, or null.</returns>
    internal static string? PreferredLanguage(HttpRequest request)
    {
        try
        {
            return request.GetTypedHeaders().AcceptLanguage
                .Where(l => l.Value.HasValue && l.Value.Value != "*")
                .OrderByDescending(l => l.Quality ?? 1)
                .Select(l => l.Value.Value)
                .FirstOrDefault();
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string Libraries(List<InviteLibrary> libraries, string nothing)
    {
        if (libraries.Count == 0)
        {
            return $"<p class=\"nothing\">{nothing}</p>";
        }

        var chips = libraries.Select(l =>
        {
            var icon = l.CollectionType switch
            {
                "movies" => MoviesIcon,
                "tvshows" => ShowsIcon,
                _ => MixedIcon
            };
            return $"<li class=\"chip\">{icon}<span>{Html.Encode(l.Name)}</span></li>";
        });
        return "<ul class=\"chips\">" + string.Concat(chips) + "</ul>";
    }

    // Keeps one of the <!--valid--> and <!--gone--> parts of the template.
    private static string Keep(string template, string part)
        => PartRegex().Replace(template, m => m.Groups[1].Value == part ? m.Groups[2].Value : string.Empty);

    private static string Fill(string template, Dictionary<string, string> values)
        => PlaceholderRegex().Replace(template, m => values.TryGetValue(m.Groups[1].Value, out var value) ? value : string.Empty);

    private static string ReadResource(string name)
    {
        using var stream = typeof(JoinController).Assembly.GetManifestResourceStream($"{typeof(Plugin).Namespace}.Resources.{name}")
            ?? throw new InvalidOperationException("Missing resource " + name);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string CspHash(string content)
        => "sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private static ContentResult Result(int status, string html) => new()
    {
        StatusCode = status,
        ContentType = "text/html; charset=utf-8",
        Content = html
    };

    [GeneratedRegex(@"<!--(valid|gone)-->(.*?)<!--/\1-->", RegexOptions.Singleline)]
    private static partial Regex PartRegex();

    [GeneratedRegex(@"\{\{(\w+)\}\}")]
    private static partial Regex PlaceholderRegex();

    // Only the executable script: the data block has a type attribute and is never run.
    [GeneratedRegex(@"<script>(.*?)</script>", RegexOptions.Singleline)]
    private static partial Regex ScriptRegex();

    [GeneratedRegex(@"<style>(.*?)</style>", RegexOptions.Singleline)]
    private static partial Regex StyleRegex();
}
