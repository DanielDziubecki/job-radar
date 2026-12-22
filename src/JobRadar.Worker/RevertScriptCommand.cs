using JobRadar.Core.Storage;

namespace JobRadar.Worker;

/// <summary>
/// The <c>revert-script &lt;migration to keep&gt;</c> command: prints the SQL that reverts every newer migration and
/// exits. It never connects to a database; <c>migrate</c> stays the only command that changes the schema.
/// </summary>
internal static class RevertScriptCommand
{
    public const string Name = "revert-script";

    /// <summary>0 when the script was printed, 2 when the arguments name no migration.</summary>
    public static async Task<int> RunAsync(IReadOnlyList<string> args, TextWriter output, TextWriter error)
    {
        var script = args.Count == 1 ? RevertScript.Create(args[0]) : null;
        if (script is null)
        {
            await error.WriteLineAsync("usage: revert-script <migration to keep, or 0 for none>").ConfigureAwait(false);
            return 2;
        }

        await output.WriteAsync(script).ConfigureAwait(false);
        return 0;
    }
}
