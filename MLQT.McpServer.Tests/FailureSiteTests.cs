using MLQT.McpServer.Helpers;

namespace MLQT.McpServer.Tests;

/// <summary>
/// What an unexpected failure says of where it was thrown: the method as written, whether it is
/// async, a lambda or a local function, never the compiler's name for it.
/// </summary>
public class FailureSiteTests
{
    private static async Task ThrowsAfterAwaitAsync()
    {
        await Task.Yield();
        throw new InvalidOperationException("late");
    }

    private static void ThrowsInALambda()
    {
        Action act = () => throw new InvalidOperationException("lambda");
        act();
    }

    private static void ThrowsInALocalFunction()
    {
        var captured = 1;
        Throw();
        void Throw() => throw new InvalidOperationException($"local {captured}");
    }

    private static void ThrowsDirectly() => throw new InvalidOperationException("plain");

    private static Exception Caught(Action act) => Assert.ThrowsAny<Exception>(act);

    [Fact]
    public async Task AnAsyncMethod_IsNamedAsWritten()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(ThrowsAfterAwaitAsync);
        Assert.Equal("FailureSiteTests.ThrowsAfterAwaitAsync", FailureSite.Of(ex));
        Assert.Equal("InvalidOperationException in FailureSiteTests.ThrowsAfterAwaitAsync: late", FailureSite.Describe(ex));
    }

    [Fact]
    public void ALambda_IsNamedByTheMethodItIsWrittenIn()
        => Assert.Equal("FailureSiteTests.ThrowsInALambda", FailureSite.Of(Caught(ThrowsInALambda)));

    [Fact]
    public void ALocalFunction_IsNamedByTheMethodItIsWrittenIn()
        => Assert.Equal("FailureSiteTests.ThrowsInALocalFunction", FailureSite.Of(Caught(ThrowsInALocalFunction)));

    [Fact]
    public void AnOrdinaryMethod_IsItsTypeAndName()
        => Assert.Equal("FailureSiteTests.ThrowsDirectly", FailureSite.Of(Caught(ThrowsDirectly)));

    [Fact]
    public void AnExceptionNeverThrown_HasNoSite()
        => Assert.Equal("InvalidOperationException: unthrown", FailureSite.Describe(new InvalidOperationException("unthrown")));
}
