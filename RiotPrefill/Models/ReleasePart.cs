namespace RiotPrefill.Models;

/// <summary>
/// One manifest of a game's release, with the names Riot's configuration lists for it ("videos_pc").  Files marked with
/// one of these names belong to the game on Windows, whatever language is picked.  The names count for this manifest only.
/// </summary>
public sealed record ReleasePart(string ManifestUrl, IReadOnlyList<string> Tags)
{
    public string ManifestName => ManifestUrl.Split('/').Last();
}
