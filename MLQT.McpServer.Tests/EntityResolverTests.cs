using Moq;
using MLQT.McpServer.Helpers;
using MLQT.Services.DataTypes;
using MLQT.Services.Interfaces;

namespace MLQT.McpServer.Tests;

/// <summary>
/// Tests for <see cref="EntityResolver"/>: a library or repository is found by its id or, case-insensitively,
/// by its name, an ambiguous name lists the ids to choose from, and a miss lists what is there.
/// </summary>
public class EntityResolverTests
{
    private static ILibraryDataService Libraries(params LoadedLibrary[] libraries)
    {
        var mock = new Mock<ILibraryDataService>();
        mock.Setup(l => l.Libraries).Returns(libraries);
        return mock.Object;
    }

    private static IRepositoryService Repositories(params Repository[] repositories)
    {
        var mock = new Mock<IRepositoryService>();
        mock.Setup(r => r.Repositories).Returns(repositories);
        mock.Setup(r => r.GetRepository(It.IsAny<string>()))
            .Returns((string id) => repositories.FirstOrDefault(r => r.Id == id));
        return mock.Object;
    }

    [Fact]
    public void ResolveLibrary_NothingLoaded_SaysSoAndNamesTheValue()
    {
        var (library, error) = EntityResolver.ResolveLibrary(Libraries(), "Lib");

        Assert.Null(library);
        Assert.NotNull(error);
        Assert.Contains("Nothing is loaded into MLQT", error.Error);
        Assert.Contains("finding library 'Lib'", error.Error);
    }

    [Fact]
    public void ResolveLibrary_ById_ReturnsThatLibrary()
    {
        var a = new LoadedLibrary { Id = "id-a", Name = "A" };
        var b = new LoadedLibrary { Id = "id-b", Name = "B" };

        var (library, error) = EntityResolver.ResolveLibrary(Libraries(a, b), "id-b");

        Assert.Null(error);
        Assert.Same(b, library);
    }

    [Fact]
    public void ResolveLibrary_ByNameIgnoringCase_ReturnsThatLibrary()
    {
        var a = new LoadedLibrary { Id = "id-a", Name = "Alpha" };

        var (library, error) = EntityResolver.ResolveLibrary(Libraries(a), "ALPHA");

        Assert.Null(error);
        Assert.Same(a, library);
    }

    [Fact]
    public void ResolveLibrary_AmbiguousName_ListsEveryMatchingId()
    {
        var a1 = new LoadedLibrary { Id = "id-1", Name = "Dup" };
        var a2 = new LoadedLibrary { Id = "id-2", Name = "dup" };
        var other = new LoadedLibrary { Id = "id-3", Name = "Other" };

        var (library, error) = EntityResolver.ResolveLibrary(Libraries(a1, a2, other), "Dup");

        Assert.Null(library);
        Assert.NotNull(error);
        Assert.Contains("Multiple loaded libraries are named 'Dup'", error.Error);
        Assert.Contains("id-1, id-2.", error.Error);
        Assert.DoesNotContain("id-3", error.Error);
    }

    [Fact]
    public void ResolveLibrary_NoMatch_ListsTheLoadedLibraries()
    {
        var a = new LoadedLibrary { Id = "id-a", Name = "Alpha" };
        var b = new LoadedLibrary { Id = "id-b", Name = "Beta" };

        var (library, error) = EntityResolver.ResolveLibrary(Libraries(a, b), "Gamma");

        Assert.Null(library);
        Assert.NotNull(error);
        Assert.Contains("No loaded library matches 'Gamma'", error.Error);
        Assert.Contains("'Alpha' (id id-a), 'Beta' (id id-b)", error.Error);
    }

    [Fact]
    public void ResolveRepository_NoneAdded_SaysToLoadOne()
    {
        var (repository, error) = EntityResolver.ResolveRepository(Repositories(), "r");

        Assert.Null(repository);
        Assert.NotNull(error);
        Assert.Contains("No repositories have been added", error.Error);
    }

    [Fact]
    public void ResolveRepository_ById_ReturnsThatRepository()
    {
        var r1 = new Repository { Id = "r1", Name = "One" };
        var r2 = new Repository { Id = "r2", Name = "Two" };

        var (repository, error) = EntityResolver.ResolveRepository(Repositories(r1, r2), "r2");

        Assert.Null(error);
        Assert.Same(r2, repository);
    }

    [Fact]
    public void ResolveRepository_ByNameIgnoringCase_ReturnsThatRepository()
    {
        var r1 = new Repository { Id = "r1", Name = "One" };

        var (repository, error) = EntityResolver.ResolveRepository(Repositories(r1), "one");

        Assert.Null(error);
        Assert.Same(r1, repository);
    }

    [Fact]
    public void ResolveRepository_AmbiguousName_ListsEveryMatchingId()
    {
        var r1 = new Repository { Id = "r1", Name = "Same" };
        var r2 = new Repository { Id = "r2", Name = "SAME" };

        var (repository, error) = EntityResolver.ResolveRepository(Repositories(r1, r2), "same");

        Assert.Null(repository);
        Assert.NotNull(error);
        Assert.Contains("Multiple repositories are named 'same'", error.Error);
        Assert.Contains("r1, r2.", error.Error);
    }

    [Fact]
    public void ResolveRepository_NoMatch_ListsTheRepositories()
    {
        var r1 = new Repository { Id = "r1", Name = "One" };
        var r2 = new Repository { Id = "r2", Name = "Two" };

        var (repository, error) = EntityResolver.ResolveRepository(Repositories(r1, r2), "Three");

        Assert.Null(repository);
        Assert.NotNull(error);
        Assert.Contains("No repository matches 'Three'", error.Error);
        Assert.Contains("'One' (id r1), 'Two' (id r2)", error.Error);
    }
}
