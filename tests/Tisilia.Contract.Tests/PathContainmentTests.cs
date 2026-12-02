using Tisilia.Generator.Ownership;
using Xunit;

namespace Tisilia.Contract.Tests;

/// <summary>Whether a path stays inside a root: the one question behind what generation writes and what a bundle carries.</summary>
public sealed class PathContainmentTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "tisilia-containment", "generated");

    [Theory]
    [InlineData("client.ts", true)]
    [InlineData("models/index.ts", true)]
    [InlineData("models/../client.ts", true)]
    // the root itself is not a file inside it
    [InlineData(".", false)]
    [InlineData("models/..", false)]
    [InlineData("../generated", false)]
    [InlineData("../client.ts", false)]
    [InlineData("models/../../client.ts", false)]
    // a sibling whose name starts with the root's is not inside it
    [InlineData("../generated-other/client.ts", false)]
    public void A_relative_path_is_inside_only_when_it_stays_under_the_root(string relative, bool inside)
    {
        var expected = inside ? Path.GetFullPath(Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar))) : null;
        // the root in every form it is written in: bare, with the platform's separator, with '/'
        foreach (var root in new[] { Root, Root + Path.DirectorySeparatorChar, Root + "/" })
        {
            Assert.Equal(expected, PathContainment.Resolve(root, relative));
        }
    }

    [Fact]
    public void A_rooted_path_is_outside()
    {
        var elsewhere = Path.Combine(Path.GetTempPath(), "tisilia-containment", "elsewhere.ts");
        Assert.Null(PathContainment.Resolve(Root, elsewhere));
        Assert.False(PathContainment.IsInside(Root, elsewhere));
    }

    [Fact]
    public void A_file_system_root_contains_what_is_under_it()
    {
        // "C:\" and "/" end with their separator already: the root is not given a second one
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        Assert.Equal(root, PathContainment.NormalizeRoot(root));
        Assert.Equal(Path.Combine(root, "client.ts"), PathContainment.Resolve(root, "client.ts"));
        Assert.Equal(Path.Combine(root, "models", "index.ts"), PathContainment.Resolve(root, "models/index.ts"));
        Assert.Null(PathContainment.Resolve(root, "."));
    }

    [Fact]
    public void A_root_is_normalized_to_one_spelling()
    {
        Assert.Equal(Root, PathContainment.NormalizeRoot(Root));
        Assert.Equal(Root, PathContainment.NormalizeRoot(Root + Path.DirectorySeparatorChar));
        Assert.Equal(Root, PathContainment.NormalizeRoot(Path.Combine(Root, "models", "..")));
    }

    [Fact]
    public void Directories_that_are_not_links_and_directories_not_created_yet_are_no_link_on_the_way()
    {
        var root = Path.Combine(Path.GetTempPath(), "tisilia-containment-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "models"));
            Assert.Null(PathContainment.LinkOnTheWay(root, Path.Combine(root, "client.ts")));
            Assert.Null(PathContainment.LinkOnTheWay(root, Path.Combine(root, "models", "index.ts")));
            Assert.Null(PathContainment.LinkOnTheWay(root, Path.Combine(root, "codecs", "deep", "index.ts")));
            // a path outside the root is not this question's to answer
            Assert.Null(PathContainment.LinkOnTheWay(root, Path.Combine(root, "..", "elsewhere.ts")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
