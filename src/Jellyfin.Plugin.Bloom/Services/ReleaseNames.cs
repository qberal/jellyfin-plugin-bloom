using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Bloom.Services;

/// <summary>
/// Turns the file names a friend's Jellyfin shows for what it could not identify into titles: "Chernobyl COMPLETE
/// Season 1" is the series "Chernobyl", "Interstellar (2014) (2014) [1080p]" the movie "Interstellar", and the episode
/// "The.Wire.S01E01.The.Target.REMASTERED" is called "The Target". Our Jellyfin can then find them in its own
/// metadata, and group them with our copies and other friends' copies.
/// </summary>
public static partial class ReleaseNames
{
    // What release names add after the title: quality, source, codecs, languages, editions. Compared once
    // lower-cased, without the brackets around them.
    private static readonly HashSet<string> Tags = new(StringComparer.OrdinalIgnoreCase)
    {
        "4k", "uhd", "fhd", "hdr", "hdr10", "hdr10+", "hdr10plus", "dv", "dovi", "sdr", "10bit", "8bit", "imax",
        "web", "webdl", "web-dl", "webrip", "web-rip", "bluray", "blu-ray", "bdrip", "brrip", "bdremux", "remux", "hdtv",
        "sdtv", "pdtv", "dvd", "dvdrip", "dvdscr", "dvd5", "dvd9", "hdrip", "vhsrip", "tvrip", "satrip", "hdlight", "mhd",
        "x264", "x265", "h264", "h265", "h.264", "h.265", "hevc", "avc", "xvid", "divx", "av1", "vp9",
        "aac", "ac3", "eac3", "dts", "dts-hd", "truehd", "atmos", "flac", "mp3", "dd5", "ddp5", "dd+", "ddp",
        "french", "truefrench", "vff", "vfq", "vfi", "vf", "vf2", "vof", "vostfr", "vost", "vo", "multi", "multi-vf2",
        "subfrench", "fastsub", "english", "dubbed", "subbed",
        "amzn", "nf", "dsnp", "hmax", "atvp", "hulu", "pcok", "cr", "max",
        "repack", "proper", "remastered", "extended", "unrated", "uncut", "internal", "limited", "custom", "ad",
    };

    /// <summary>
    /// Whether a friend's item has nothing to identify it by: its name is all our Jellyfin has.
    /// </summary>
    /// <param name="providerIds">The item's provider ids.</param>
    /// <returns>Whether it has none of TMDB, IMDb or TVDB.</returns>
    public static bool IsUnidentified(IReadOnlyDictionary<string, string>? providerIds) => !OwnedIndex.Keys(providerIds).Any();

    /// <summary>
    /// Cleans the name of a movie or series a friend's Jellyfin could not identify.
    /// </summary>
    /// <param name="name">Its name there, often its folder or file name.</param>
    /// <param name="year">Its year there, if any.</param>
    /// <param name="series">True for a series: season numbers are dropped, and a year next to them too (it is the
    /// season's, not the series').</param>
    /// <returns>The title and its year, or the name and year unchanged when nothing looks like a file name.</returns>
    public static (string Name, int? Year) Clean(string name, int? year, bool series)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return (name, year);
        }

        var s = Undot(name.Trim());
        int? foundYear = null;
        var season = false;

        // "[1080p]", "[x850rr2]": never part of a title. "(2014)", "(Season 2)", "(VHSRIP)": only what they hold.
        s = SquareBrackets().Replace(s, " ");
        s = Parentheses().Replace(s, m =>
        {
            var inner = m.Groups[1].Value.Trim();
            if (AsYear(inner) is int y)
            {
                foundYear ??= y;
                return " ";
            }

            if (series && SeasonWords().IsMatch(inner))
            {
                season = true;
                return " ";
            }

            return Words(inner).Any(w => IsTag(w.Text)) ? " " : m.Value;
        });

        var release = name.IndexOf(' ', StringComparison.Ordinal) < 0 || Words(s).Any(w => IsStrongTag(w.Text));
        if (series)
        {
            // "Breaking.Bad.S01E01.Pilot" is an episode file taken for a series: the series is what comes before.
            var episode = EpisodeMarker().Match(s);
            if (episode.Success && episode.Index > 0)
            {
                s = s[..episode.Index];
                season = true;
            }

            var cleaned = SeasonWords().Replace(s, " ");
            season |= cleaned != s;
            s = cleaned;
        }

        // Everything from the first tag on: "Koh-Lanta S34E11 FRENCH TF1P". Words a title may hold too ("Max", "Web")
        // only end the title of a name that is clearly a file name.
        var words = Words(s).ToList();
        for (var i = 1; i < words.Count; i++)
        {
            if (IsStrongTag(words[i].Text) || (release && IsTag(words[i].Text)))
            {
                s = s[..words[i].Index];
                words = words.Take(i).ToList();
                break;
            }
        }

        // "Inception 2010" (from "Inception.2010.1080p"): the year ends the title of a release name.
        if (release && words.Count > 1 && AsYear(words[^1].Text) is int last)
        {
            foundYear ??= last;
            s = s[..words[^1].Index];
        }

        s = Tidy(s);
        if (s.Length == 0)
        {
            return (name, year);
        }

        return (s, series && season ? null : year ?? foundYear);
    }

    /// <summary>
    /// The title of a friend's episode whose name is its file name ("The.Wire.S01E01.The.Target.REMASTERED" →
    /// "The Target"); other names are kept.
    /// </summary>
    /// <param name="name">The episode's name on the friend's server.</param>
    /// <returns>Its title, or null when the file name holds none: our Jellyfin then looks it up.</returns>
    public static string? EpisodeTitle(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return name;
        }

        var marker = EpisodeMarker().Match(name);
        if (!marker.Success)
        {
            return name;
        }

        // What follows the episode number: its title, if any, then tags.
        var rest = name[(marker.Index + marker.Length)..];
        var release = name.IndexOf(' ', StringComparison.Ordinal) < 0;
        if (release)
        {
            rest = DotsAndUnderscores().Replace(rest, " ");
        }

        rest = SquareBrackets().Replace(rest, " ");
        rest = Parentheses().Replace(rest, m => Words(m.Groups[1].Value).Any(w => IsTag(w.Text)) ? " " : m.Value);
        release |= Words(rest).Any(w => IsStrongTag(w.Text));
        foreach (var word in Words(rest))
        {
            if (IsStrongTag(word.Text) || (release && IsTag(word.Text)))
            {
                rest = rest[..word.Index];
                break;
            }
        }

        rest = Tidy(rest);
        return rest.Any(char.IsLetter) ? rest : null;
    }

    private static string Undot(string s)
        => s.IndexOf(' ', StringComparison.Ordinal) < 0 && DottedWords().IsMatch(s) ? DotsAndUnderscores().Replace(s, " ") : s;

    private static int? AsYear(string s)
        => s.Length == 4 && int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var y) && y >= 1900 && y <= DateTime.UtcNow.Year + 2 ? y : null;

    private static bool IsTag(string word)
    {
        var w = word.Trim('(', ')', '[', ']', '{', '}', ',', ';', '.');
        if (w.Length == 0)
        {
            return false;
        }

        // "H265-THESYNDiCATE", "WEB-DL-GROUP": the tag before the release group's name.
        return Tags.Contains(w) || IsStrongTag(w) || (w.IndexOf('-', StringComparison.Ordinal) is var dash and > 0 && Tags.Contains(w[..dash]));
    }

    // Tags no title word looks like: a name holding one is a release name.
    private static bool IsStrongTag(string word)
    {
        var w = word.Trim('(', ')', '[', ']', '{', '}', ',', ';', '.');
        var dash = w.IndexOf('-', StringComparison.Ordinal);
        if (dash > 0 && !w.Equals("web-dl", StringComparison.OrdinalIgnoreCase) && !w.Equals("blu-ray", StringComparison.OrdinalIgnoreCase))
        {
            w = w[..dash];
        }

        return Resolution().IsMatch(w) || StrongTags().IsMatch(w);
    }

    private static IEnumerable<(string Text, int Index)> Words(string s)
        => Word().Matches(s).Select(m => (m.Value, m.Index));

    private static string Tidy(string s) => Spaces().Replace(s, " ").Trim(' ', '-', '–', '—', '_', '.', ',', ':', ';', '+', '&');

    [GeneratedRegex(@"\S+")]
    private static partial Regex Word();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\[[^\]]*\]")]
    private static partial Regex SquareBrackets();

    [GeneratedRegex(@"\(([^()]*)\)")]
    private static partial Regex Parentheses();

    // "Movie.Title.2010", "Show_Name": words joined by dots or underscores, as in file names.
    [GeneratedRegex(@"\p{L}[._]\p{L}|\p{L}{2,}[._]\d|\d[._]\p{L}{2,}")]
    private static partial Regex DottedWords();

    [GeneratedRegex(@"[._]+")]
    private static partial Regex DotsAndUnderscores();

    // S01E02, s1e2, S01E01E02, S01.E02.
    [GeneratedRegex(@"(?<![\p{L}\d])S\d{1,2}[ ._-]?E\d{1,4}(?:[ ._-]?E\d{1,4})*(?!\d)", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeMarker();

    // Season 1, Saison 2, Seasons 1-3, S01, S01-S03, COMPLETE, Intégrale, Complete Series.
    [GeneratedRegex(@"(?<![\p{L}\d])(?:(?:the\s+)?complete(?:\s+series)?|int[ée]grale|(?:seasons?|saisons?)\s*\d{1,2}(?:\s*(?:-|à|a|to|&)\s*\d{1,2})?|S\d{1,2}(?:\s*-\s*S?\d{1,2})?)(?![\p{L}\d])", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonWords();

    [GeneratedRegex(@"^\d{3,4}[pi]$", RegexOptions.IgnoreCase)]
    private static partial Regex Resolution();

    [GeneratedRegex(@"^(?:x26[45]|h\.?26[45]|hevc|xvid|divx|web-?dl|web-?rip|webdl|blu-?ray|bd-?rip|br-?rip|bdremux|remux|hdtv|sdtv|pdtv|dvd-?rip|hd-?rip|vhs-?rip|tv-?rip|10bit|truefrench|vostfr|multi-vf2?)$", RegexOptions.IgnoreCase)]
    private static partial Regex StrongTags();
}
