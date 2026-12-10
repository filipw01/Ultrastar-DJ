using UltrastarDJ.App.Localization;
using Avalonia.Data.Converters;
using UltrastarDJ.Core.Songs;

namespace UltrastarDJ.App.ViewModels;

/// <summary>
/// Library filter entries with their song count (<see cref="SongFacets"/>): "French (1,812)". Bound as a MultiBinding of
/// the entry and the view model's current facets, so every search or filter change re-labels all entries.
/// ConverterParameter names the filter: language, genre, tag, rating or source.
/// </summary>
public static class FacetConverters
{
    public static readonly IMultiValueConverter Label = new FacetConverter(opacity: false);

    /// <summary>
    /// The closed filter box: just the entry's name ("Language" in the UI language for the no-filter entry). Values:
    /// [entry, the language code — only there so the box follows a language switch].
    /// </summary>
    public static readonly IMultiValueConverter Name = new FuncMultiValueConverter<object?, string>(v => EntryName(v.FirstOrDefault(), kind: null));

    /// <summary><see cref="Name"/> for the Tags filter, whose <see cref="Song.DraftTag"/> entry reads "Drafts".</summary>
    public static readonly IMultiValueConverter TagName = new FuncMultiValueConverter<object?, string>(v => EntryName(v.FirstOrDefault(), "tag"));

    private static string EntryName(object? entry, string? kind) => (kind, entry) switch
    {
        (_, LibraryViewModel.AnyLanguage) => L.T("library.filter_language"),
        (_, LibraryViewModel.AnyGenre) => L.T("library.filter_genre"),
        (_, LibraryViewModel.AnyTag) => L.T("library.filter_tags"),
        ("tag", string s) when s.Equals(Song.DraftTag, StringComparison.OrdinalIgnoreCase) => L.T("library.filter_drafts"),
        (_, RatingOption r) => r.Text,
        (_, null) => "",
        _ => entry.ToString() ?? "",
    };

    /// <summary>Entries that would show nothing (and unplugged sources) are greyed, still selectable.</summary>
    public static readonly IMultiValueConverter Opacity = new FacetConverter(opacity: true);

    // Values: [entry, facets]; parameter: the filter's name.
    private sealed class FacetConverter(bool opacity) : IMultiValueConverter
    {
        public object? Convert(IList<object?> values, Type targetType, object? parameter, System.Globalization.CultureInfo culture)
        {
            object? entry = values.Count > 0 ? values[0] : null;
            if (entry is null)
            {
                return opacity ? 1.0 : "";
            }

            int count = Count(entry, values.Count > 1 ? values[1] as SongFacets : null, parameter as string);
            if (!opacity)
            {
                // Rating entries with an icon draw it themselves: their text is just the label.
                string label = EntryName(entry, parameter as string);
                return $"{label} ({count.ToString("N0", culture)})";
            }

            double greyed = entry is SourceOption { IsAvailable: false } ? 0.45 : 1.0;
            return count == 0 ? Math.Min(greyed, 0.4) : greyed;
        }
    }

    // The first entry of each filter ("Language", "Rating", "All sources") means no filter: the facet's total.
    private static int Count(object entry, SongFacets? f, string? kind)
    {
        if (f is null)
        {
            return 0;
        }

        return (kind, entry) switch
        {
            ("language", string s) => s == LibraryViewModel.AnyLanguage ? f.LanguageTotal : f.Languages.GetValueOrDefault(s),
            ("genre", string s) => s == LibraryViewModel.AnyGenre ? f.GenreTotal : f.Genres.GetValueOrDefault(s),
            ("tag", string s) => s == LibraryViewModel.AnyTag ? f.TagTotal : f.Tags.GetValueOrDefault(s),
            ("rating", RatingOption r) => r.Favourites ? f.Favourites : r.Broken ? f.Broken : r.Blacklisted ? f.Blacklisted : r.Duets ? f.Duets : r.Stars is { } n ? f.Stars.GetValueOrDefault(n) : f.StarsTotal,
            ("source", SourceOption o) => o.Key switch
            {
                SourceOption.AllKey => f.SourcesTotal,
                SourceOption.LocalKey => f.Sources.Where(kv => kv.Key != UsdbCatalogEntry.SourceId).Sum(kv => kv.Value),
                string id => f.Sources.GetValueOrDefault(id),
            },
            _ => 0,
        };
    }
}
