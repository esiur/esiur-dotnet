using System.Diagnostics;

namespace Esiur.Tests.Unit;

/// <summary>
/// A stack overflow cannot be caught and ends the process, so what may cause one runs in a process
/// of its own: this assembly again, with the name of a scenario (<see cref="Run"/>). The scenarios
/// are run by <see cref="StackSafetyTests"/>.
/// </summary>
public static class StackProbe
{
    public const string Passed = "probe passed";

    /// <summary>The entry point of the test assembly; the test host does not use it.</summary>
    public static async Task<int> Main(string[] arguments)
    {
        if (arguments.Length == 0)
            return 0;

        try
        {
            await Scenario(arguments);
            Console.WriteLine(Passed);
            return 0;
        }
        catch (Exception exception)
        {
            Console.WriteLine(exception);
            return 1;
        }
    }

    static Task Scenario(string[] arguments) => arguments[0] switch
    {
        "values" => LargeValueScenarios.Run(arguments[1], int.Parse(arguments[2])),
        "nested" => Threaded(() => NestedValueScenarios.Run(arguments[1], int.Parse(arguments[2]))),
        "handshake" => NestedValueScenarios.Handshake(arguments[1], int.Parse(arguments[2])),
        "request" => NestedValueScenarios.Request(arguments[1], int.Parse(arguments[2])),
        "replies" => Threaded(() => NestedValueScenarios.Replies(arguments[1], int.Parse(arguments[2]))),
        "compose" => LargeValueScenarios.Compose(arguments[1], int.Parse(arguments[2])),
        "flood" => SocketFloodScenarios.Run(arguments[1], int.Parse(arguments[2])),
        "chain" => LargeValueScenarios.ResourceChain(int.Parse(arguments[1])),
        _ => throw new ArgumentException($"There is no scenario {arguments[0]}."),
    };

    /// <summary>Runs on a thread whose stack is the one a thread pool thread has on Windows.</summary>
    static Task Threaded(Action body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { body(); }
            catch (Exception exception) { failure = exception; }
        }, 1536 * 1024);

        thread.Start();
        thread.Join();
        return failure == null ? Task.CompletedTask : Task.FromException(failure);
    }

    /// <summary>Runs a scenario in a process of its own and fails unless it passed.</summary>
    public static async Task Run(params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(typeof(StackProbe).Assembly.Location);
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();

        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
        }
        catch (TimeoutException)
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail($"The probe `{string.Join(" ", arguments)}` did not end.\n{await output}");
        }

        var text = await output + "\n" + await error;

        // The trace of a stack overflow has thousands of lines that say the same.
        if (text.Length > 4000)
            text = text[..4000] + " ...";

        Assert.True(process.ExitCode == 0 && text.Contains(Passed),
            $"The probe `{string.Join(" ", arguments)}` ended with {process.ExitCode}.\n{text}");
    }
}
