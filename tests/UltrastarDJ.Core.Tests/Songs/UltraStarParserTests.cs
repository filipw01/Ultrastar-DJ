using UltrastarDJ.Core.Songs;

namespace UltrastarDJ.Core.Tests.Songs;

public class UltraStarParserTests
{
    private const string Sample = """
        #TITLE:Test Song
        #ARTIST:Tester
        #BPM:300,5
        #GAP:16528
        #MP3:song.mp3
        #VIDEO:clip.mp4
        #COVER:co.jpg
        #VIDEOGAP:19,5
        #END:120000
        #YEAR:1999
        #LANGUAGE:English
        : -466 4 5 Hel
        : -460 4 7 lo 
        *  0 8 12 world
        - 10
        F 12 4 0 free
        R 16 4 0 rap
        G 20 4 0 grap
        E
        """;

    [Fact]
    public void ParseHeader_HandlesCommaDecimalsAndUnits()
    {
        SongHeader h = UltraStarParser.ParseHeader(Sample);

        Assert.Equal("Test Song", h.Title);
        Assert.Equal(300.5, h.Bpm);
        Assert.Equal(16528, h.GapMs);
        Assert.Equal(19.5, h.VideoGapSec);
        Assert.Equal(120000, h.EndMs);
        Assert.Equal(1999, h.Year);
        Assert.Equal("clip.mp4", h.Video);
        Assert.Null(h.YouTubeId);
    }

    [Theory]
    [InlineData("#VIDEO:https://www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("#VIDEO:https://youtu.be/dQw4w9WgXcQ")]
    [InlineData("#YOUTUBE:dQw4w9WgXcQ")]
    [InlineData("#VIDEO:dQw4w9WgXcQ")]
    [InlineData("#VIDEO:a=dQw4w9WgXcQ,co=cover-5849d589864f0.jpg,bg=bg-5467c92bb8e04.jpg")]
    [InlineData("#VIDEO:v=dQw4w9WgXcQ")]
    [InlineData("#VIDEO:co=cover.jpg,a=dQw4w9WgXcQ")]
    public void ParseHeader_VideoTagWithYouTube_BecomesYouTubeId(string tag)
    {
        SongHeader h = UltraStarParser.ParseHeader($"#TITLE:a\n#ARTIST:b\n{tag}\n");

        Assert.Equal("dQw4w9WgXcQ", h.YouTubeId);
        Assert.Null(h.Video);
    }

    [Fact]
    public void ParseHeader_AudioTagIsAliasForMp3()
    {
        Assert.Equal("x.m4a", UltraStarParser.ParseHeader("#AUDIO:x.m4a\n").Mp3);
    }

    [Fact]
    public void ParseHeader_RelativeIsDetected()
    {
        Assert.True(UltraStarParser.ParseHeader("#RELATIVE:yes\n").Relative);
    }

    [Fact]
    public void ParseNotes_KeepsNegativeBeatsAndSyllableSpaces()
    {
        IReadOnlyList<NoteTrack> tracks = UltraStarParser.ParseNotes(Sample);

        NoteTrack t = Assert.Single(tracks);
        Assert.Equal(2, t.Lines.Count);
        LyricLine first = t.Lines[0];
        Assert.Equal(-466, first.Notes[0].StartBeat);
        Assert.Equal(-466, first.FirstNoteBeat);
        Assert.Equal(0, first.StartBeat); // parser default for the first line — that is why FirstNoteBeat exists
        Assert.Equal("Hel", first.Notes[0].Syllable);
        Assert.Equal("lo ", first.Notes[1].Syllable); // trailing space = word boundary
        Assert.Equal(NoteType.Golden, first.Notes[2].Type);
        Assert.Equal(12, first.Notes[2].UsPitch);
    }

    [Fact]
    public void ParseNotes_SecondLineStartsAtLineBreakBeat_AndParsesAllTypes()
    {
        LyricLine second = UltraStarParser.ParseNotes(Sample)[0].Lines[1];

        Assert.Equal(10, second.StartBeat);
        Assert.Equal([NoteType.Freestyle, NoteType.Rap, NoteType.RapGolden], second.Notes.Select(n => n.Type));
    }

    [Fact]
    public void ParseNotes_TypeLetterWithColon_IsTheSameNoteType()
    {
        // Some editors write freestyle as "F:" (seen in "Ben Harper - Golden Rapnotes"); the notes were dropped.
        IReadOnlyList<NoteTrack> tracks = UltraStarParser.ParseNotes(": 0 1 2 I \nF: 25 6 7 you \nR: 40 2 3 rap\nE\n");

        Note[] notes = [.. tracks[0].Lines[0].Notes];
        Assert.Equal([NoteType.Normal, NoteType.Freestyle, NoteType.Rap], notes.Select(n => n.Type));
        Assert.Equal((25, 6, 7, "you "), (notes[1].StartBeat, notes[1].LengthBeats, notes[1].UsPitch, notes[1].Syllable));
    }

    [Fact]
    public void ParseNotes_Duet_ProducesTwoTracks()
    {
        const string duet = "P1\n: 0 2 0 a\n- 4\nP2\n: 8 2 0 b\nE\n";

        IReadOnlyList<NoteTrack> tracks = UltraStarParser.ParseNotes(duet);

        Assert.Equal(2, tracks.Count);
        Assert.Equal(0, tracks[0].Player);
        Assert.Equal(1, tracks[1].Player);
        Assert.Equal("b", tracks[1].Lines[0].Notes[0].Syllable);
    }

    [Fact]
    public void ParseNotes_CrLf_DoesNotLeakCarriageReturnIntoSyllable()
    {
        IReadOnlyList<NoteTrack> tracks = UltraStarParser.ParseNotes(": 0 2 0 hi\r\n: 2 2 0 there\r\nE\r\n");

        Assert.Equal("hi", tracks[0].Lines[0].Notes[0].Syllable);
    }

    [Fact]
    public void ParseSong_ResolvesSiblingPathsAndFiltersVideoExtensions()
    {
        string txt = Path.Combine(Path.GetTempPath(), "songs", "A - B", "a.txt");

        Song? song = UltraStarParser.ParseSong(txt, "src1", Sample);

        Assert.NotNull(song);
        Assert.Equal("src1::" + txt, song.Id);
        Assert.Equal(Path.Combine(Path.GetDirectoryName(txt)!, "song.mp3"), song.AudioPath);
        Assert.Equal(Path.Combine(Path.GetDirectoryName(txt)!, "clip.mp4"), song.VideoPath);
        Assert.Equal(19.5, song.VideoGapSec);
    }

    [Fact]
    public void ParseSong_MissingTitle_ReturnsNull()
    {
        Assert.Null(UltraStarParser.ParseSong("/x.txt", "s", "#ARTIST:only\n"));
    }

    [Fact]
    public void ParseSong_DefaultsBpmWhenMissing()
    {
        Assert.Equal(120, UltraStarParser.ParseSong("/x.txt", "s", "#TITLE:t\n#ARTIST:a\n")!.Bpm);
    }

    [Theory]
    [InlineData("#P1:Bradley Cooper\n#P2:Lady Gaga\n")]                      // newer files
    [InlineData("#DUETSINGERP1:Bradley Cooper\n#DUETSINGERP2:Lady Gaga\n")]  // older files
    [InlineData("#VIDEO:v=bo_efYhYU2A,co=x.jpg,p1=Bradley Cooper,p2=Lady Gaga\n")]   // USDB: inside #VIDEO
    public void DuetSingerNames_AreRead(string tags)
    {
        SongHeader h = UltraStarParser.ParseHeader("#TITLE:Shallow\n#ARTIST:x\n" + tags);
        Assert.Equal(("Bradley Cooper", "Lady Gaga"), (h.Voice1, h.Voice2));
    }

    [Fact]
    public void UsdbVideoTag_StillGivesTheYouTubeId()
        => Assert.Equal("bo_efYhYU2A", UltraStarParser.ParseHeader("#VIDEO:v=bo_efYhYU2A,co=x.jpg,p1=A,p2=B\n").YouTubeId);

    [Fact]
    public void ParseSong_ReadsTags_AndDraftIgnoringCase()
    {
        const string text = "#TITLE:T\n#ARTIST:A\n#BPM:300\n#TAGS:draft, Christmas, Party\n: 0 4 5 La\nE\n";

        Song song = UltraStarParser.ParseSong("/x/a.txt", "a", text)!;

        Assert.Equal("draft, Christmas, Party", song.Tags);
        Assert.True(song.IsDraft);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Christmas, Party")]
    [InlineData("Drafty")]
    public void IsDraft_OnlyForTheWholeDraftEntry(string? tags)
        => Assert.False(new Song { Id = "a", SourceId = "a", Title = "T", Artist = "A", Bpm = 300, Tags = tags }.IsDraft);
}
