namespace FileFerry.Core.Domain.Paths;

/// <summary>
/// The naming rule of a conflicted copy: "&lt;stem&gt; (conflicted copy &lt;stamp&gt;)&lt;ext&gt;" with the stamp
/// UTC "yyyyMMdd'T'HHmmss". The side that writes the name and the side that finds copies live
/// in this one class — a drift between two spellings would turn every lookup into NotFound.
/// </summary>
public static class ConflictCopyNames
{
    private const string Marker = " (conflicted copy ";

    /// <summary>
    /// The two halves of a plain name that Build and IsCopyOf both work from. A leading dot
    /// marks a hidden name, not an extension — for ".htaccess" the whole name is the stem
    /// (Path.GetExtension would hand back the entire name and split the rule in two).
    /// </summary>
    public static (string Stem, string Extension) Split(string name)
    {
        var extension = Path.GetExtension(name);
        return extension == name ? (name, string.Empty) : (name[..^extension.Length], extension);
    }

    /// <summary>
    /// The copy name for <paramref name="path"/> at <paramref name="now"/> — same parent; the
    /// UTC stamp keeps one instant one name in any device zone, and names sort by time.
    /// </summary>
    public static RelativePath Build(RelativePath path, DateTimeOffset now)
    {
        var (stem, extension) = Split(path.Name);
        var stamp = now.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        return path.Parent.Combine($"{stem}{Marker}{stamp}){extension}");
    }

    /// <summary>
    /// Whether <paramref name="name"/> is a copy of the file "&lt;stem&gt;&lt;ext&gt;" — the strict shape,
    /// not a substring claim.
    /// </summary>
    public static bool IsCopyOf(string name, string stem, string extension)
    {
        if (!name.StartsWith(stem, StringComparison.Ordinal)
            || !name.EndsWith(extension, StringComparison.Ordinal)
            || name.Length != stem.Length + Marker.Length + 15 + 1 + extension.Length
            || !name.AsSpan(stem.Length, Marker.Length).Equals(Marker, StringComparison.Ordinal))
        {
            return false; // the stamp is 14 digits around a 'T'
        }

        var stamp = name[(stem.Length + Marker.Length)..(name.Length - extension.Length - 1)];
        return stamp.Length == 15
            && stamp[8] == 'T'
            && stamp[..8].All(char.IsAsciiDigit)
            && stamp[9..].All(char.IsAsciiDigit);
    }
}
