using FileFerry.Core.Domain;
using FileFerry.Core.Domain.Paths;

namespace FileFerry.Core.Tests.Domain;

/// <summary>
/// The writer and the finder of conflicted copies share one naming rule: every shape the
/// build side produces must be recognized by the match side (a miss turns the conflicts
/// screen into NotFound), and near-misses must stay foreign.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ConflictCopyNamesTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 9, 14, 30, 5, TimeSpan.FromHours(2));

    [Theory]
    [InlineData("Docs/a.txt")]
    [InlineData("Docs/a b.txt")]
    [InlineData("Docs/.htaccess")]
    [InlineData("Docs/a.b.txt")]
    [InlineData("Docs/файл.docx")]
    public void Match_side_recognizes_every_shape_build_side_produces(string raw)
    {
        var path = RelativePath.Parse(raw);
        var copy = ConflictCopyNames.Build(path, At);

        var (stem, extension) = ConflictCopyNames.Split(path.Name);
        Assert.True(ConflictCopyNames.IsCopyOf(copy.Name, stem, extension));
        Assert.Equal(path.Parent, copy.Parent);
    }

    [Fact]
    public void Stamp_is_utc_one_name_for_one_instant_any_zone()
    {
        var east = ConflictCopyNames.Build(RelativePath.Parse("a.txt"), new DateTimeOffset(2026, 12, 9, 16, 30, 5, TimeSpan.FromHours(2)));
        var west = ConflictCopyNames.Build(RelativePath.Parse("a.txt"), new DateTimeOffset(2026, 12, 9, 7, 30, 5, TimeSpan.FromHours(-7)));

        Assert.Equal(east.Name, west.Name);
    }

    [Theory]
    [InlineData("a.txt")]
    [InlineData("a (conflicted copy 20261209T14305).txt")] // stamp too short
    [InlineData("a (conflicted copy 20261209143055).txt")] // separator gone
    [InlineData("a (conflict copy 20261209T143055).txt")] // marker misspelled
    [InlineData("a (conflicted copy 20261209T143055)")] // extension demanded
    [InlineData("b (conflicted copy 20261209T143055).txt")] // other stem
    public void Foreign_shapes_stay_foreign(string name) =>
        Assert.False(ConflictCopyNames.IsCopyOf(name, "a", ".txt"));
}
