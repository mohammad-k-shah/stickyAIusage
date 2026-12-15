using System.Diagnostics;
using StickyAIusage.Health;

namespace StickyAIusage.Services;

/// <summary>
/// Asks Claude Code to renew its own expired sign-in token, so the usage service source
/// doesn't wait for days on people who only use Claude Desktop. Claude Desktop signs in on
/// its own and never renews the token Claude Code saved in <c>~/.claude</c>; Claude Code's
/// command line renews it on any command that reads the sign-in (checked 2026-12-15 with
/// 2.1.310: <c>claude auth status</c> rewrote an expired <c>.credentials.json</c> with a token
/// good for eight more hours; <c>claude --version</c> did not).
///
/// The app still never writes the credentials or talks to the sign-in service: Claude Code
/// renews them itself, with its own client. <c>auth status</c> opens no browser, makes no
/// model call and spends nothing. Its output names the account, so it is never logged.
/// </summary>
public static class ClaudeTokenRenewal
{
    public static readonly IReadOnlyList<string> Arguments = ["auth", "status"];

    /// <summary>Claude Code's start-up plus one token request; a hung one is stopped.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>One renewal attempt with the <c>claude</c> <paramref name="findClaude"/> finds at
    /// that moment (installed later is found later). True when Claude Code ran and exited cleanly;
    /// the caller reads the sign-in again to see whether the token actually changed.</summary>
    public static Func<CancellationToken, Task<bool>> With(IClaudeCli cli, Func<string?> findClaude) => async cancellationToken =>
    {
        if (findClaude() is not { } claude)
        {
            DiagnosticLog.WriteInfo("Claude Code's token has expired, and no claude command was found to renew it " +
                                    "(on PATH, in ~/.local/bin, or Claude Desktop's own copy).");
            return false;
        }
        var watch = Stopwatch.StartNew();
        var run = await cli.RunAsync(claude, Arguments, Timeout, cancellationToken);
        DiagnosticLog.WriteInfo($"Asked Claude Code to renew its token ({(PluginInstaller.IsDesktopCopy(claude) ? "Claude Desktop's copy" : "claude")}" +
                                $" auth status): {(run.TimedOut ? "timed out" : "exit " + run.ExitCode)} after {watch.Elapsed.TotalSeconds:0.0}s.");
        return !run.TimedOut && run.ExitCode == 0;
    };

    /// <summary>The real thing: <c>claude</c> on this computer, started without a window.</summary>
    public static Func<CancellationToken, Task<bool>> ForThisComputer() =>
        With(new ClaudeCliProcess(), PluginInstaller.FindClaudeOnThisComputer);
}
