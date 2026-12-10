namespace UltrastarDJ.Core.Songs;

public enum SongSort
{
    Artist,
    Title,
    Year,
    Language,
    Source,
    /// <summary>By USDB views; local songs (no views) count as lowest.</summary>
    Rating,
    Genre,
    Edition,
    Creator,
    Bpm,
    Tags,
}

/// <summary>
/// Library search, filters and sort. Text comparisons ignore case. Ties break by artist (or by title when
/// sorting by artist), always ascending.
/// </summary>
public sealed record SongQuery
{
    /// <summary>
    /// Words to find in title or artist (<see cref="SongSearch"/>: accents, punctuation and order ignored); empty
    /// matches everything. Fewer than <see cref="SimilarBelow"/> songs found → songs with a typo's distance are added.
    /// </summary>
    public string Search { get; init; } = "";

    /// <summary>Below this many plain matches, the search also lists songs that match with a typo or two.</summary>
    public const int SimilarBelow = 10;
    /// <summary><c>null</c> = any language. One entry of the song's list ("French" finds "English, French").</summary>
    public string? Language { get; init; }
    /// <summary><c>null</c> = any genre. One entry of the song's list, like <see cref="Language"/>.</summary>
    public string? Genre { get; init; }
    /// <summary><c>null</c> = any tag. One entry of the song's <see cref="Song.Tags"/>; <see cref="Song.DraftTag"/> finds the drafts.</summary>
    public string? Tag { get; init; }
    /// <summary>Song sources to keep (<see cref="Song.SourceId"/>); <c>null</c> = all sources.</summary>
    public IReadOnlySet<string>? SourceIds { get; init; }
    /// <summary>Exact <see cref="Song.Stars"/>; songs without stars (local) are dropped. <c>null</c> = no rating filter.</summary>
    public int? Stars { get; init; }
    /// <summary>The rating filter's "Favourites": only songs in <see cref="FavouriteIds"/>.</summary>
    public bool FavouritesOnly { get; init; }
    /// <summary>The DJ's favourites (song ids) — filtered on with <see cref="FavouritesOnly"/>, counted in the facets.</summary>
    public IReadOnlySet<string> FavouriteIds { get; init; } = new HashSet<string>();
    /// <summary>The rating filter's "Duets": only songs with two voices (<see cref="Song.IsDuet"/>).</summary>
    public bool DuetsOnly { get; init; }
    /// <summary>The rating filter's "Broken" (shown while broken songs are): only songs in <see cref="BrokenIds"/>.</summary>
    public bool BrokenOnly { get; init; }
    /// <summary>Songs the DJ marked broken — filtered on with <see cref="BrokenOnly"/>, counted in the facets.</summary>
    public IReadOnlySet<string> BrokenIds { get; init; } = new HashSet<string>();
    /// <summary>The rating filter's "Blacklisted" (shown while blacklisted songs are): only songs in <see cref="BlacklistedIds"/>.</summary>
    public bool BlacklistedOnly { get; init; }
    /// <summary>Songs the DJ blacklisted — filtered on with <see cref="BlacklistedOnly"/>, counted in the facets.</summary>
    public IReadOnlySet<string> BlacklistedIds { get; init; } = new HashSet<string>();
    /// <summary>Songs left out everywhere, filters and counts included (broken or blacklisted songs while they are not shown).</summary>
    public IReadOnlySet<string>? Hidden { get; init; }
    public SongSort SortBy { get; init; } = SongSort.Artist;
    public bool Descending { get; init; }

    // One predicate per filter, so SongFacets can count each filter's entries under all the others.
    public bool MatchesSearch(Song s) => SongSearch.For(Search).Matches(s);

    public bool MatchesLanguage(Song s) => Language is null || ValueList.Contains(s.Language, Language, ValueList.LanguageSeparators);
    public bool MatchesGenre(Song s) => Genre is null || ValueList.Contains(s.Genre, Genre, ValueList.GenreSeparators);
    public bool MatchesTag(Song s) => Tag is null || ValueList.Contains(s.Tags, Tag, ValueList.TagSeparators);
    public bool MatchesStars(Song s) => FavouritesOnly ? FavouriteIds.Contains(s.Id)
        : BrokenOnly ? BrokenIds.Contains(s.Id)
        : BlacklistedOnly ? BlacklistedIds.Contains(s.Id)
        : DuetsOnly ? s.IsDuet
        : Stars is not { } stars || s.Stars == stars;
    public bool IsHidden(Song s) => Hidden is not null && Hidden.Contains(s.Id);
    public bool MatchesSource(Song s) => SourceIds is null || SourceIds.Contains(s.SourceId);

    /// <param name="songs">The whole library.</param>
    /// <param name="sourceLabel">Display name of a source id; sorting by source orders by this, not by the id.</param>
    public IEnumerable<Song> Apply(IEnumerable<Song> songs, Func<string, string> sourceLabel)
    {
        SongSearch search = SongSearch.For(Search);
        bool Filters(Song s) => !IsHidden(s) && MatchesLanguage(s) && MatchesGenre(s) && MatchesTag(s) && MatchesStars(s) && MatchesSource(s);
        List<Song> filtered = [.. songs.Where(s => Filters(s) && search.Matches(s))];
        // Few songs found: a typo is likely — songs that match with one are added (never when the search found plenty).
        if (!search.IsEmpty && filtered.Count < SimilarBelow)
        {
            filtered.AddRange(songs.Where(s => Filters(s) && !search.Matches(s) && search.MatchesSimilar(s)));
        }

        IOrderedEnumerable<Song> sorted = SortBy switch
        {
            SongSort.Title => Order(filtered, s => s.Title),
            SongSort.Year => Order(filtered, s => s.Year ?? 0),
            SongSort.Language => Order(filtered, s => s.Language ?? ""),
            SongSort.Source => Order(filtered, s => sourceLabel(s.SourceId)),
            SongSort.Rating => Order(filtered, s => s.UsdbViews ?? -1),
            SongSort.Genre => Order(filtered, s => s.Genre ?? ""),
            SongSort.Edition => Order(filtered, s => s.Edition ?? ""),
            SongSort.Creator => Order(filtered, s => s.Creator ?? ""),
            SongSort.Bpm => Order(filtered, s => s.Bpm),
            SongSort.Tags => Order(filtered, s => s.Tags ?? ""),
            _ => Order(filtered, s => s.Artist),
        };

        return SortBy == SongSort.Artist
            ? sorted.ThenBy(s => s.Title, StringComparer.OrdinalIgnoreCase)
            : sorted.ThenBy(s => s.Artist, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Title, StringComparer.OrdinalIgnoreCase);
    }

    private IOrderedEnumerable<Song> Order<TKey>(IEnumerable<Song> songs, Func<Song, TKey> key)
    {
        IComparer<TKey>? cmp = typeof(TKey) == typeof(string) ? (IComparer<TKey>)StringComparer.OrdinalIgnoreCase : null;
        return Descending ? songs.OrderByDescending(key, cmp) : songs.OrderBy(key, cmp);
    }
}
