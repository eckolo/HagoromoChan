using System;
using System.IO;
using System.Collections.Generic;

namespace HagoromoChan.Testing;

internal enum TestDiagnosticLevel { Warning, Error, Critical }

/// <summary>Only the catch site knows whether the test can continue.
/// The closed test runner reports exception summaries at the selected severity
/// and full exception stack traces at Debug, independent of test result records.
/// This helper is test-only: it never enumerates Exception.Data or environments.</summary>
internal static class TestDiagnostic
{
    // Use an explicit UTF-8 pipe contract without changing the attached
    // terminal's encoding or the encoding of normal interactive output.
    internal static void ConfigureRedirectedConsole()
    {
        static TextWriter Utf8(Stream stream) => new StreamWriter(stream, new System.Text.UTF8Encoding(false))
        { AutoFlush = true };
        if (Console.IsOutputRedirected) Console.SetOut(Utf8(Console.OpenStandardOutput()));
        if (Console.IsErrorRedirected) Console.SetError(Utf8(Console.OpenStandardError()));
    }

    internal static void Exception(TestDiagnosticLevel level, string stage,
        Exception exception, TextWriter? output = null, string? syntheticAssertion = null)
    {
        output ??= Console.Out;
        var severity = level.ToString().ToUpperInvariant();
        // An exception message may contain CR/LF and text resembling a test
        // result. Keep every emitted line inside its diagnostic envelope.
        static string SingleLine(string value) => value.Replace('\r', ' ').Replace('\n', ' ');
        var pending = new Queue<(Exception Error, string Relation)>();
        pending.Enqueue((exception, "exception"));
        while (pending.TryDequeue(out var item))
        {
            var error = item.Error;
            var summary = $"{severity} {SingleLine(stage)} {item.Relation}: {error.GetType().FullName} " +
                $"(HRESULT=0x{error.HResult:X8}): {SingleLine(error.Message)}";
            if (ReferenceEquals(error, exception) && syntheticAssertion is not null &&
                !string.Equals(syntheticAssertion, error.Message, StringComparison.Ordinal))
                summary += ": " + SingleLine(syntheticAssertion);
            output.WriteLine(summary);
            // All stack lines, including multiline frames, have a Debug
            // prefix so the runner can filter without changing final status.
            var stack = error.StackTrace;
            if (string.IsNullOrEmpty(stack))
                output.WriteLine($"DEBUG {SingleLine(stage)} {item.Relation} stack: <unavailable>");
            else
                foreach (var line in stack.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
                    output.WriteLine($"DEBUG {SingleLine(stage)} {item.Relation} stack: {line}");
            if (error is AggregateException aggregate)
            {
                for (var i = 0; i < aggregate.InnerExceptions.Count; i++)
                    pending.Enqueue((aggregate.InnerExceptions[i], item.Relation + $".inner[{i}]"));
            }
            else if (error.InnerException is { } inner)
                pending.Enqueue((inner, item.Relation + ".inner"));
        }
    }
}
