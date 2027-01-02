using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Jellyfin.Plugin.Bloom.Models;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Bloom.Services;

/// <summary>
/// An audio or subtitle track inside a friend's file, from their catalog: written to the item's .nfo, Kodi style.
/// </summary>
/// <param name="Type">Audio or Subtitle.</param>
/// <param name="Index">Position among the streams of the file.</param>
/// <param name="Codec">Codec (eac3, subrip...), if known.</param>
public sealed record TrackDetails(MediaStreamType Type, int Index, string? Codec)
{
    /// <summary>Highest position accepted from a friend.</summary>
    public const int MaxIndex = 999;

    /// <summary>Most tracks accepted for one file.</summary>
    public const int MaxTracks = 200;

    /// <summary>Gets the codec profile ("DTS-HD MA"...).</summary>
    public string? Profile { get; init; }

    /// <summary>Gets the language (ISO 639-2).</summary>
    public string? Language { get; init; }

    /// <summary>Gets the title.</summary>
    public string? Title { get; init; }

    /// <summary>Gets the number of audio channels.</summary>
    public int? Channels { get; init; }

    /// <summary>Gets the audio channel layout ("5.1", "stereo"...).</summary>
    public string? Layout { get; init; }

    /// <summary>Gets a value indicating whether this is a default track.</summary>
    public bool Default { get; init; }

    /// <summary>Gets a value indicating whether the track is forced.</summary>
    public bool Forced { get; init; }

    /// <summary>Gets a value indicating whether it is for the hearing impaired.</summary>
    public bool HearingImpaired { get; init; }

    /// <summary>Gets a value indicating whether it is in the original language.</summary>
    public bool Original { get; init; }

    /// <summary>
    /// Position of a stream inside its file. Jellyfin numbers the external files next to a video (subtitles, audio)
    /// before the streams of the video itself, and a friend does not have the same external files.
    /// </summary>
    /// <param name="streams">All streams of the item.</param>
    /// <param name="stream">One of them, inside the file.</param>
    /// <returns>The position, from 0.</returns>
    public static int IndexInFile(IEnumerable<MediaStream> streams, MediaStream stream)
        => stream.Index - streams.Count(s => s.IsExternal && s.Index < stream.Index);

    /// <summary>
    /// Lists the tracks inside one of our files, for the catalog.
    /// </summary>
    /// <param name="streams">All streams of the item.</param>
    /// <returns>The audio and subtitle tracks, or null when there are none.</returns>
    public static List<CatalogTrack>? Export(IReadOnlyList<MediaStream> streams)
    {
        var tracks = streams
            .Where(s => !s.IsExternal && s.Type is MediaStreamType.Audio or MediaStreamType.Subtitle)
            .Take(MaxTracks)
            .Select(s => new CatalogTrack
            {
                Type = s.Type.ToString(),
                Index = IndexInFile(streams, s),
                Codec = s.Codec,
                Profile = s.Profile,
                Language = s.Language,
                Title = s.Title,
                Channels = s.Channels,
                Layout = s.ChannelLayout,
                Default = s.IsDefault,
                Forced = s.IsForced,
                HearingImpaired = s.IsHearingImpaired,
                Original = s.IsOriginal
            })
            .ToList();
        return tracks.Count == 0 ? null : tracks;
    }

    /// <summary>
    /// Sums up the audio and subtitle tracks inside a file. Two servers that find the same value know the same tracks,
    /// with the same numbers: part of the protocol, so it cannot change.
    /// </summary>
    /// <param name="streams">All streams of the item.</param>
    /// <returns>The value, or null when the tracks are not all known.</returns>
    public static string? Fingerprint(IReadOnlyList<MediaStream> streams)
    {
        var tracks = (Export(streams) ?? []).Select(From).OfType<TrackDetails>().OrderBy(t => t.Index).ToList();
        if (tracks.Count is 0 or >= MaxTracks || tracks.Count != streams.Count(s => !s.IsExternal && s.Type is MediaStreamType.Audio or MediaStreamType.Subtitle))
        {
            return null;
        }

        var text = string.Concat(tracks.Select(t => string.Create(CultureInfo.InvariantCulture, $"{t.Type}|{t.Index}|{t.Codec}|{t.Language}|{t.Title}|{t.Forced}|{t.HearingImpaired}\n")));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
    }

    /// <summary>
    /// Reads a track of a friend's catalog.
    /// </summary>
    /// <param name="track">The track.</param>
    /// <returns>The details, or null when they make no sense.</returns>
    public static TrackDetails? From(CatalogTrack? track) => track is null ? null : Create(track.Type, track.Index, track.Codec, track.Channels) is not TrackDetails details ? null : details with
    {
        Profile = CleanText(track.Profile, 64),
        Language = CleanLanguage(track.Language),
        Title = CleanText(track.Title, 200),
        Layout = CleanText(track.Layout, 32),
        Default = track.Default,
        Forced = track.Forced,
        HearingImpaired = track.HearingImpaired,
        Original = track.Original
    };

    /// <summary>
    /// Reads a track back from what <see cref="Write"/> wrote.
    /// </summary>
    /// <param name="track">An <c>audio</c> or <c>subtitle</c> element.</param>
    /// <returns>The details, or null when there is no position (Kodi writes none) or they make no sense.</returns>
    public static TrackDetails? Parse(XElement track)
    {
        int? Number(string name) => int.TryParse(track.Element(name)?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;
        bool Flag(string name) => string.Equals(track.Element(name)?.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase);

        return Create(track.Name.LocalName, Number("index"), track.Element("codec")?.Value, Number("channels")) is not TrackDetails details ? null : details with
        {
            Profile = CleanText(track.Element("profile")?.Value, 64),
            Language = CleanLanguage(track.Element("language")?.Value),
            Title = CleanText(track.Element("title")?.Value, 200),
            Layout = CleanText(track.Element("layout")?.Value, 32),
            Default = Flag("default"),
            Forced = Flag("forced"),
            HearingImpaired = Flag("hearingimpaired"),
            Original = Flag("original")
        };
    }

    /// <summary>
    /// Writes the track as Kodi's <c>audio</c> or <c>subtitle</c>, plus what Kodi has no element for.
    /// </summary>
    /// <param name="w">Writer, inside <c>fileinfo/streamdetails</c>.</param>
    public void Write(XmlWriter w)
    {
        void Text(string name, string? value)
        {
            if (value is not null)
            {
                w.WriteElementString(name, value);
            }
        }

        void Flag(string name, bool value) => Text(name, value ? "true" : null);

        w.WriteStartElement(Type == MediaStreamType.Audio ? "audio" : "subtitle");
        Text("codec", Codec);
        Text("language", Language);
        Text("channels", Channels?.ToString(CultureInfo.InvariantCulture));
        Text("index", Index.ToString(CultureInfo.InvariantCulture));
        Text("profile", Profile);
        Text("layout", Layout);
        Text("title", Title);
        Flag("default", Default);
        Flag("forced", Forced);
        Flag("hearingimpaired", HearingImpaired);
        Flag("original", Original);
        w.WriteEndElement();
    }

    /// <summary>
    /// Builds the stream Jellyfin would have found by probing the friend's file.
    /// </summary>
    /// <returns>The stream, numbered as in the file.</returns>
    public MediaStream ToStream() => new()
    {
        Type = Type,
        Index = Index,
        Codec = Codec,
        Profile = Profile,
        Language = Language,
        Title = Title,
        Channels = Channels,
        ChannelLayout = Layout,
        IsDefault = Default,
        IsForced = Forced,
        IsHearingImpaired = HearingImpaired,
        IsOriginal = Original
    };

    private static TrackDetails? Create(string? type, int? index, string? codec, int? channels)
    {
        MediaStreamType? kind = type?.ToLowerInvariant() switch
        {
            "audio" => MediaStreamType.Audio,
            "subtitle" => MediaStreamType.Subtitle,
            _ => null
        };
        return kind is null || index is not (>= 0 and <= MaxIndex)
            ? null
            : new TrackDetails(kind.Value, index.Value, VideoDetails.CleanCodec(codec)) { Channels = kind == MediaStreamType.Audio && channels is > 0 and <= 64 ? channels : null };
    }

    private static string? CleanLanguage(string? language)
    {
        var clean = new string((language ?? string.Empty).Where(c => char.IsAsciiLetterOrDigit(c) || c == '-').Take(12).ToArray());
        return clean.Length == 0 ? null : clean;
    }

    private static string? CleanText(string? text, int max)
    {
        // One line, without what XML cannot hold: the .nfo gives back exactly what is written. Cleaned again once cut,
        // which may leave half a character.
        var line = string.Join(' ', NfoBuilder.Clean(text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var clean = line.Length > max ? NfoBuilder.Clean(line[..max]).TrimEnd() : line;
        return clean.Length == 0 ? null : clean;
    }
}

/// <summary>
/// The streams inside a friend's file: its video, audio and subtitle tracks.
/// </summary>
/// <param name="Video">The video.</param>
/// <param name="Tracks">The audio and subtitle tracks, in the order of the file (none from older friends).</param>
public sealed record FriendStreams(VideoDetails Video, IReadOnlyList<TrackDetails> Tracks)
{
    /// <summary>
    /// Reads the streams of a friend's catalog item.
    /// </summary>
    /// <param name="item">Friend's movie or episode.</param>
    /// <returns>The streams, or null when the friend did not send the size of the video.</returns>
    public static FriendStreams? From(CatalogItem item)
        => VideoDetails.From(item) is VideoDetails video ? new FriendStreams(video, Sort(video, (item.Tracks ?? []).Select(TrackDetails.From))) : null;

    /// <summary>
    /// Reads the streams back from an .nfo written by <see cref="Write"/>.
    /// </summary>
    /// <param name="nfo">Content of the .nfo.</param>
    /// <returns>The streams, or null when there are none (or the file is not valid).</returns>
    public static FriendStreams? Parse(string nfo)
    {
        XElement? details;
        try
        {
            using var reader = XmlReader.Create(new StringReader(nfo), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            details = XDocument.Load(reader).Root?.Element("fileinfo")?.Element("streamdetails");
        }
        catch (XmlException)
        {
            return null;
        }

        return VideoDetails.Parse(details?.Element("video")) is VideoDetails video ? new FriendStreams(video, Sort(video, details!.Elements().Select(TrackDetails.Parse))) : null;
    }

    /// <summary>
    /// Whether Jellyfin found this video stream itself, by probing the file (Bloom never fills these fields).
    /// </summary>
    /// <param name="video">Video stream of an item.</param>
    /// <returns>True when it comes from Jellyfin.</returns>
    public static bool IsProbed(MediaStream video) => video.TimeBase is not null || video.PixelFormat is not null;

    /// <summary>
    /// Sums up what Bloom fills in a list of streams, to tell whether anything needs saving.
    /// </summary>
    /// <param name="streams">Streams of an item.</param>
    /// <returns>One comparable value per stream.</returns>
    public static List<object> Describe(IEnumerable<MediaStream> streams) => streams
        .OrderBy(s => s.Index)
        .Select(s => (object)(
            (s.Index, s.Type, s.IsExternal, s.Path, s.Codec, s.Width, s.Height, s.Type == MediaStreamType.Video ? s.VideoRangeType : default),
            (s.Profile, s.Language, s.Title, s.Channels, s.ChannelLayout),
            (s.IsDefault, s.IsForced, s.IsHearingImpaired, s.IsOriginal)))
        .ToList();

    /// <summary>
    /// Writes the streams as Kodi's <c>fileinfo/streamdetails</c>.
    /// </summary>
    /// <param name="w">Writer, inside the root element of the .nfo.</param>
    public void Write(XmlWriter w)
    {
        w.WriteStartElement("fileinfo");
        w.WriteStartElement("streamdetails");
        Video.Write(w);
        foreach (var track in Tracks)
        {
            track.Write(w);
        }

        w.WriteEndElement();
        w.WriteEndElement();
    }

    /// <summary>
    /// Builds the streams of the item, numbered exactly as Jellyfin will when it probes the file: apps send back the
    /// number of the track chosen before playback, and Jellyfin only probes once playback starts. The files next to
    /// the .strm (the friend's subtitles) come first, then the streams of the file.
    /// </summary>
    /// <param name="existing">What Jellyfin has now: only the external files are kept (and numbered again).</param>
    /// <param name="embedded">Which subtitles inside videos the library shows.</param>
    /// <returns>The streams.</returns>
    public List<MediaStream> ToStreams(IEnumerable<MediaStream> existing, EmbeddedSubtitleOptions embedded)
    {
        var streams = existing.Where(s => s.IsExternal).OrderBy(s => s.Index).ToList();
        var first = streams.Count;
        for (var i = 0; i < first; i++)
        {
            streams[i].Index = i;
        }

        foreach (var stream in Tracks.Select(t => t.ToStream()).Append(Video.ToStream()).OrderBy(s => s.Index))
        {
            // Jellyfin leaves these out after numbering the streams: the others keep their number.
            if (stream.Type == MediaStreamType.Subtitle
                && (embedded == EmbeddedSubtitleOptions.AllowNone
                    || embedded == (stream.IsTextSubtitleStream ? EmbeddedSubtitleOptions.AllowImage : EmbeddedSubtitleOptions.AllowText)))
            {
                continue;
            }

            stream.Index += first;
            streams.Add(stream);
        }

        return streams;
    }

    private static List<TrackDetails> Sort(VideoDetails video, IEnumerable<TrackDetails?> tracks)
        => tracks.OfType<TrackDetails>().Where(t => t.Index != video.Index).DistinctBy(t => t.Index).OrderBy(t => t.Index).Take(TrackDetails.MaxTracks).ToList();
}
