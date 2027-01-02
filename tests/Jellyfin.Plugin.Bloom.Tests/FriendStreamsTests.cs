using System.Text.Json;
using System.Xml.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Bloom.Models;
using Jellyfin.Plugin.Bloom.Services;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.Bloom.Tests;

public sealed class FriendStreamsTests
{
    private static MediaStream Stream(int index, MediaStreamType type, string codec, string? language = null, bool external = false) => new()
    {
        Index = index,
        Type = type,
        Codec = codec,
        Language = language,
        IsExternal = external,
        Path = external ? $"/friend/{index}.srt" : null
    };

    // As Jellyfin numbers a probed file: the subtitle files next to it first, then what is inside.
    private static List<MediaStream> Probed() =>
    [
        Stream(0, MediaStreamType.Subtitle, "subrip", "eng", external: true),
        Stream(1, MediaStreamType.Subtitle, "subrip", "fra", external: true),
        Stream(2, MediaStreamType.Video, "hevc"),
        new MediaStream
        {
            Index = 3, Type = MediaStreamType.Audio, Codec = "dts", Profile = "DTS-HD MA", Language = "eng", Title = "Original <5.1> & co 🎧",
            Channels = 6, ChannelLayout = "5.1", IsDefault = true, IsOriginal = true
        },
        Stream(4, MediaStreamType.Audio, "aac", "fra"),
        new MediaStream { Index = 5, Type = MediaStreamType.Subtitle, Codec = "subrip", Language = "fra", IsForced = true },
        new MediaStream { Index = 6, Type = MediaStreamType.Subtitle, Codec = "PGSSUB", Language = "eng", IsHearingImpaired = true }
    ];

    private static CatalogItem Item(List<MediaStream> streams) => new()
    {
        Id = "aaaaaaaaaaaa",
        Type = "Movie",
        Name = "Dune",
        Width = 3840,
        Height = 2160,
        VideoCodec = "hevc",
        VideoRange = "SDR",
        VideoIndex = TrackDetails.IndexInFile(streams, streams.First(s => s.Type == MediaStreamType.Video)),
        Tracks = TrackDetails.Export(streams)
    };

    // The whole way: a friend's catalog, over the network, to the .nfo, and back.
    private static FriendStreams Transfer(CatalogItem item)
    {
        var received = JsonSerializer.Deserialize<CatalogItem>(JsonSerializer.Serialize(item, Json.Options), Json.Options)!;
        return FriendStreams.Parse(NfoBuilder.Movie(received, "Alice"))!;
    }

    [Fact]
    public void TracksArriveAsTheFriendHasThem()
    {
        var streams = Transfer(Item(Probed())).ToStreams([], EmbeddedSubtitleOptions.AllowAll);

        Assert.Equal([0, 1, 2, 3, 4], streams.Select(s => s.Index));
        var audio = streams[1];
        Assert.Equal((MediaStreamType.Audio, "dts", "DTS-HD MA", "eng", "Original <5.1> & co 🎧"), (audio.Type, audio.Codec, audio.Profile, audio.Language, audio.Title));
        Assert.Equal((6, "5.1", true, true), (audio.Channels, audio.ChannelLayout, audio.IsDefault, audio.IsOriginal));
        Assert.Equal((MediaStreamType.Subtitle, "fra", true, false), (streams[3].Type, streams[3].Language, streams[3].IsForced, streams[3].IsHearingImpaired));
        Assert.Equal(("pgssub", false, true), (streams[4].Codec, streams[4].IsForced, streams[4].IsHearingImpaired));
        Assert.All(streams, s => Assert.False(s.IsExternal));

        // Apps show the same names as once probed.
        Assert.Equal(Probed().Where(s => s.Type == MediaStreamType.Audio).Select(s => s.DisplayTitle), streams.Where(s => s.Type == MediaStreamType.Audio).Select(s => s.DisplayTitle));
    }

    [Fact]
    public void TracksHaveTheNumberJellyfinWillGiveThem()
    {
        // We have three subtitle files where the friend has two: every number moves by one.
        MediaStream[] existing = [Stream(0, MediaStreamType.Video, "hevc"), Stream(4, MediaStreamType.Subtitle, "subrip", "deu", external: true), Stream(1, MediaStreamType.Subtitle, "subrip", "eng", external: true), Stream(2, MediaStreamType.Subtitle, "subrip", "fra", external: true)];
        var streams = Transfer(Item(Probed())).ToStreams(existing, EmbeddedSubtitleOptions.AllowAll);

        Assert.Equal(Enumerable.Range(0, 8), streams.Select(s => s.Index));
        Assert.Equal(["eng", "fra", "deu"], streams.Take(3).Select(s => s.Language));
        Assert.All(streams.Take(3), s => Assert.True(s.IsExternal));
        Assert.Equal(MediaStreamType.Video, streams[3].Type);
        Assert.Equal((MediaStreamType.Audio, "eng"), (streams[4].Type, streams[4].Language));
    }

    [Fact]
    public void BothServersSumUpTheTracksTheSameWay()
    {
        // Never changes: friends with another version of Bloom compare it with theirs.
        var friends = TrackDetails.Fingerprint(Probed());
        Assert.Equal("8c4688dd05c20b45f1cbe9b71500fe73", friends);

        // From their catalog, with our own subtitle files next to the .strm.
        Assert.Equal(friends, TrackDetails.Fingerprint(Transfer(Item(Probed())).ToStreams([Stream(0, MediaStreamType.Subtitle, "subrip", "deu", external: true)], EmbeddedSubtitleOptions.AllowAll)));

        // Once analysed by our Jellyfin: no subtitle file at all, and what only Jellyfin finds.
        var analysed = Probed().Skip(2).ToList();
        analysed.ForEach(s => (s.Index, s.TimeBase, s.BitRate) = (s.Index - 2, "1/1000", 1000));
        Assert.Equal(friends, TrackDetails.Fingerprint(analysed));
    }

    [Fact]
    public void TracksThatDifferAreNoticed()
    {
        var friends = TrackDetails.Fingerprint(Probed());
        Action<List<MediaStream>>[] changes =
        [
            s => (s[5].Language, s[6].Language) = (s[6].Language, s[5].Language),
            s => s[5].IsForced = false,
            s => s[6].Title = "SDH",
            s => s[6].Codec = "subrip",
            s => s[6].Type = MediaStreamType.Audio,
            s => s.RemoveAt(4),
            s => s.RemoveAt(6),
            s => s.RemoveAll(t => t.Index == 1),
            s => s.Add(Stream(7, MediaStreamType.Subtitle, "subrip", "fra"))
        ];
        foreach (var change in changes)
        {
            var streams = Probed();
            change(streams);
            Assert.NotEqual(friends, TrackDetails.Fingerprint(streams));
        }

        // Tracks that we do not know all of.
        Assert.Null(TrackDetails.Fingerprint([]));
        Assert.Null(TrackDetails.Fingerprint([Stream(0, MediaStreamType.Video, "hevc"), Stream(1, MediaStreamType.Subtitle, "subrip", external: true)]));
        Assert.Null(TrackDetails.Fingerprint([.. Probed(), .. Enumerable.Range(7, TrackDetails.MaxTracks).Select(i => Stream(i, MediaStreamType.Subtitle, "subrip"))]));
        Assert.Null(TrackDetails.Fingerprint([.. Probed(), Stream(TrackDetails.MaxIndex + 3, MediaStreamType.Subtitle, "subrip")]));
    }

    [Fact]
    public void ThePlaceOfTheVideoInTheFileIsKept()
    {
        List<MediaStream> friend = [Stream(0, MediaStreamType.Audio, "aac", "eng"), Stream(1, MediaStreamType.Video, "h264"), Stream(2, MediaStreamType.Audio, "aac", "fra")];
        var streams = Transfer(Item(friend)).ToStreams([], EmbeddedSubtitleOptions.AllowAll);

        Assert.Equal([MediaStreamType.Audio, MediaStreamType.Video, MediaStreamType.Audio], streams.Select(s => s.Type));
        Assert.Equal([0, 1, 2], streams.Select(s => s.Index));
    }

    [Theory]
    [InlineData(EmbeddedSubtitleOptions.AllowAll, new[] { 0, 1, 2, 3, 4 })]
    [InlineData(EmbeddedSubtitleOptions.AllowText, new[] { 0, 1, 2, 3 })]
    [InlineData(EmbeddedSubtitleOptions.AllowImage, new[] { 0, 1, 2, 4 })]
    [InlineData(EmbeddedSubtitleOptions.AllowNone, new[] { 0, 1, 2 })]
    public void OurLibraryChoosesWhichSubtitlesItShows(EmbeddedSubtitleOptions embedded, int[] numbers)
        => Assert.Equal(numbers, Transfer(Item(Probed())).ToStreams([], embedded).Select(s => s.Index));

    [Fact]
    public void OlderFriendsStillGiveTheirVideo()
    {
        var item = Item(Probed());
        item.VideoIndex = null;
        item.Tracks = null;
        var details = Transfer(item);

        Assert.Empty(details.Tracks);
        var streams = details.ToStreams([Stream(1, MediaStreamType.Subtitle, "subrip", "fra", external: true)], EmbeddedSubtitleOptions.AllowAll);
        Assert.Equal([(0, MediaStreamType.Subtitle), (1, MediaStreamType.Video)], streams.Select(s => (s.Index, s.Type)));
    }

    [Fact]
    public void NothingIsSavedTwice()
    {
        var details = Transfer(Item(Probed()));
        var saved = details.ToStreams([Stream(1, MediaStreamType.Subtitle, "subrip", "fra", external: true)], EmbeddedSubtitleOptions.AllowAll);
        var before = FriendStreams.Describe(saved);

        Assert.Equal(before, FriendStreams.Describe(details.ToStreams(saved, EmbeddedSubtitleOptions.AllowAll)));

        // What Bloom 0.4.9 wrote (the video first, no tracks) is replaced.
        MediaStream[] old = [details.Video.ToStream(), Stream(1, MediaStreamType.Subtitle, "subrip", "fra", external: true)];
        before = FriendStreams.Describe(old);
        Assert.NotEqual(before, FriendStreams.Describe(details.ToStreams(old, EmbeddedSubtitleOptions.AllowAll)));
    }

    [Fact]
    public void WhatJellyfinProbedIsRecognized()
    {
        Assert.False(FriendStreams.IsProbed(new VideoDetails("hevc", 3840, 2160, VideoRangeType.HDR10).ToStream()));
        Assert.True(FriendStreams.IsProbed(new MediaStream { Type = MediaStreamType.Video, TimeBase = "1/1000" }));
    }

    [Fact]
    public void WhatAFriendSendsIsCleanedUp()
    {
        var item = Item(Probed());
        item.Tracks =
        [
            null!,
            new CatalogTrack { Type = "Video", Index = 1 },
            new CatalogTrack { Type = "Audio", Index = -1 },
            new CatalogTrack { Type = "Audio", Index = int.MaxValue },
            new CatalogTrack { Type = "Audio", Index = 0, Title = "the place of the video" },
            new CatalogTrack { Type = null!, Index = 1 },
            new CatalogTrack { Type = "Audio", Index = 1, Codec = " AAC <x>", Language = "../fra", Title = " a\u0001\n b ", Channels = -3 },
            new CatalogTrack { Type = "Subtitle", Index = 1, Title = "same place" },
            new CatalogTrack { Type = "Subtitle", Index = 2, Title = new string('x', 199) + "🎧" }
        ];
        var details = FriendStreams.From(item)!;

        Assert.Equal([1, 2], details.Tracks.Select(t => t.Index));
        Assert.Equal(("aacx", "fra", "a b", null), (details.Tracks[0].Codec, details.Tracks[0].Language, details.Tracks[0].Title, details.Tracks[0].Channels));
        Assert.Equal(new string('x', 199), details.Tracks[1].Title);
        Assert.Equal(details.Tracks, Transfer(item).Tracks);

        item.Tracks = Enumerable.Range(1, 900).Select(i => new CatalogTrack { Type = "Audio", Index = i }).ToList();
        Assert.Equal(TrackDetails.MaxTracks, FriendStreams.From(item)!.Tracks.Count);
    }

    [Fact]
    public void NfoUsesKodisStreamDetails()
    {
        var details = XDocument.Parse(NfoBuilder.Movie(Item(Probed()), "Alice")).Root!.Element("fileinfo")!.Element("streamdetails")!;

        Assert.Equal(["video", "audio", "audio", "subtitle", "subtitle"], details.Elements().Select(e => e.Name.LocalName));
        Assert.Equal(["dts", "eng", "6"], new[] { "codec", "language", "channels" }.Select(n => details.Element("audio")!.Element(n)!.Value));
        Assert.Equal("fra", details.Element("subtitle")!.Element("language")!.Value);

        // Kodi's own .nfo does not say where the tracks are: they cannot be numbered.
        Assert.Empty(FriendStreams.Parse("<movie><fileinfo><streamdetails><video><width>1920</width><height>1080</height></video><audio><codec>aac</codec></audio></streamdetails></fileinfo></movie>")!.Tracks);
    }
}
