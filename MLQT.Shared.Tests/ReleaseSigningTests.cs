using System.Text.RegularExpressions;
using Xunit;

namespace MLQT.Shared.Tests;

/// <summary>
/// The decisions the release workflow's code signing carries, which nothing runs before a tag does.
/// </summary>
/// <remarks>
/// <para>Signing happens only for a tag, in the home repository, so no pull request and no dry run
/// ever executes these steps: a change that breaks them is found by the next release, or - worse -
/// is not found, and a step that lost its condition asks Azure for a signature from a build that
/// was never meant to have one. What can be held without running them is their shape: every step
/// that touches Azure is gated, the gate means "a tag, and configured", and the order is binaries,
/// installer, signature, check.</para>
///
/// <para>Text over a workflow file, as <see cref="TestRunnerScriptTests"/> is, and for the same
/// reason: these are settings, and the failure mode is somebody changing one without meaning to.</para>
/// </remarks>
public class ReleaseSigningTests
{
    private const string Gate = "if: env.SIGN == 'true'";

    private static string Release()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "MLQT.slnx")))
                return File.ReadAllText(Path.Combine(dir.FullName, ".github", "workflows", "release.yml"))
                           .Replace("\r\n", "\n");
            dir = dir.Parent;
        }
        throw new InvalidOperationException("repository root not found");
    }

    /// <summary>The steps of the workflow, each as its own text, split where a step begins.</summary>
    private static List<string> Steps(string workflow) =>
        [.. Regex.Split(workflow, @"(?m)^      - ").Skip(1)];

    [Fact]
    public void EveryStepThatReachesAzureIsGated()
    {
        // A step that signs in or signs without the gate runs on a dispatched dry run and on a
        // fork's tag. Azure would refuse both, so the cost is a failed build rather than a leaked
        // signature - but "an unsigned build must still work" is the promise, and this is it.
        var reaching = Steps(Release())
            .Where(s => s.Contains("uses: azure/") || s.Contains("steps.signable.outputs.files"))
            .ToList();

        // Sign in, sign the tools, sign the installer, check the signatures.
        Assert.Equal(4, reaching.Count);
        Assert.All(reaching, step => Assert.Contains(Gate, step));
    }

    [Fact]
    public void TheGateIsATagInAConfiguredRepository()
    {
        var release = Release();

        // Both halves. Without the tag half a dry run signs; without the variable half a fork's tag
        // fails at the sign-in instead of building unsigned.
        Assert.Contains(
            "SIGN: ${{ startsWith(github.ref, 'refs/tags/') && vars.SIGNING_ACCOUNT_NAME != '' }}", release);

        // And the environment is chosen by the same condition, because the environment's name is
        // what Azure trusts: a job that could be in 'release' without the gate could sign.
        Assert.Contains(
            "environment: ${{ (startsWith(github.ref, 'refs/tags/') && vars.SIGNING_ACCOUNT_NAME != '') && 'release' || 'dry-run' }}",
            release);
    }

    [Fact]
    public void NothingSignsOnAPullRequest()
    {
        // The trigger list is the first line of defence: this workflow does not run for a pull
        // request at all, so a fork's proposed change to it is never executed with anything.
        var triggers = Regex.Match(Release(), @"(?m)^on:\n(?<body>(?:  .*\n|\n)*)").Groups["body"].Value;

        Assert.Contains("  push:\n", triggers);
        Assert.DoesNotContain("pull_request", triggers);
    }

    [Fact]
    public void TheToolsAreSignedBeforeTheyArePackedAndTheInstallerAfter()
    {
        var release = Release();

        int At(string step)
        {
            var index = release.IndexOf("- name: " + step + "\n", StringComparison.Ordinal);
            Assert.True(index >= 0, $"release.yml has no step named '{step}'");
            return index;
        }

        // Signed after packing, the binaries inside the installer are the unsigned ones. Signed
        // before the install step, what is installed and exercised is what ships.
        var order = new[]
        {
            "Publish the three tools into one tree",
            "Sign the tools",
            "Build the installer",
            "Sign the installer",
            "Check every signature",
            "Install it, and run what it installed",
            "Create GitHub Release",
        }.Select(At).ToList();

        Assert.Equal(order.Order(), order);
    }

    [Fact]
    public void NoCredentialIsWrittenIntoTheWorkflow()
    {
        var release = Release();

        // OpenID Connect, so there is no client secret to store; and the identifiers come from the
        // environment's secrets and the repository's variables, never from this public file.
        Assert.DoesNotContain("client-secret", release);
        Assert.DoesNotContain("creds:", release);

        foreach (var input in new[] { "client-id", "tenant-id", "subscription-id" })
            Assert.Matches($@"(?m)^\s+{input}: \$\{{\{{ secrets\.[A-Z_]+ \}}\}}$", release);

        foreach (var input in new[] { "endpoint", "signing-account-name", "certificate-profile-name" })
            Assert.Equal(2, Regex.Matches(release, $@"(?m)^\s+{input}: \$\{{\{{ vars\.[A-Z_]+ \}}\}}$").Count);
    }

    [Fact]
    public void ASignatureIsCheckedAndNotOnlyAskedFor()
    {
        var release = Release();

        // The action reporting success is not Windows accepting the file. Both conditions matter:
        // an unverifiable signature, and a valid one with no timestamp, which stops verifying when
        // its three-day certificate expires - after the release has been published.
        Assert.Contains("Get-AuthenticodeSignature", release);
        Assert.Contains("$signature.Status -ne 'Valid'", release);
        Assert.Contains("-not $signature.TimeStamperCertificate", release);
    }
}
