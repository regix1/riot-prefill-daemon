#nullable enable

using RiotPrefill.Api;

namespace RiotPrefill.Models;

/// <summary>
/// What the cache holds of one game, stored by the manager and in the game's marker file as
/// "manifest names|languages", for example "02E01938AE89B069.manifest|de_DE,en".  A game in several parts has the name
/// of each, joined by "+" in the order of the parts, so a new version of one part is a new version of the game.
/// </summary>
public sealed record CachedVersion
{
    public string Manifest { get; }

    /// <summary>Sorted and without repeats, so the same choice always gives the same text.</summary>
    public IReadOnlyList<string> Languages { get; }

    public CachedVersion(string manifest, IEnumerable<string> languages)
    {
        Manifest = manifest;
        string[] sorted = languages.Distinct().Order(StringComparer.Ordinal).ToArray();
        Languages = sorted.Contains("all") ? ["all"] : sorted;
    }

    /// <summary>A text from before languages were stored has no "|" and gives an empty list, which covers no language.</summary>
    public static CachedVersion Parse(string? text)
    {
        string[] parts = (text ?? "").Split('|', 2);
        return new CachedVersion(parts[0], parts.Length == 2 ? parts[1].Split(',') : []);
    }

    public override string ToString() => $"{Manifest}|{string.Join(',', Languages)}";

    /// <summary>The text <see cref="Manifest"/> holds for a release.</summary>
    public static string ManifestNames(IReadOnlyList<ReleasePart> parts) => string.Join('+', parts.Select(part => part.ManifestName));

    public bool Covers(IReadOnlyList<string> languages)
        => languages.All(language => Languages.Any(stored => stored == "all" || Includes(stored, language)));

    /// <summary>
    /// The version to store after a run: the languages of the run, and those already stored for the same manifest.
    /// A list over the limit would not fit where the manager stores it, so then only the run's languages are kept and
    /// a language left out is downloaded again.
    /// </summary>
    public CachedVersion With(CachedVersion stored)
    {
        if (stored.Manifest != Manifest) return this;
        var both = new CachedVersion(Manifest, Languages.Concat(stored.Languages));
        return both.Languages.Count > SocketCommandInterface.MaxLanguages ? this : both;
    }

    /// <summary>
    /// "en" includes "en" and "en_GB", and "en_GB" only itself.  The "_" matters: Riot names its video files
    /// "videos_pc" in the same list, which "vi" for Vietnamese must not match.
    /// </summary>
    internal static bool Includes(string entry, string language)
        => string.Equals(language, entry, StringComparison.OrdinalIgnoreCase)
            || language.StartsWith(entry + "_", StringComparison.OrdinalIgnoreCase);
}
