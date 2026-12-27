using System;
using System.IO;
using System.Linq;
using System.Diagnostics;

namespace HagoromoChan.Testing;

internal enum TestDiagnosticLevel { Warning, Error, Critical }

/// <summary>Only the catch site knows whether the test can continue.
/// Exception messages, Data, ToString(), file paths and inner exception
/// payloads are not a safe diagnostic contract, even in an automated test.</summary>
internal static class TestDiagnostic
{
    internal static void Exception(TestDiagnosticLevel level, string stage,
        Exception exception, TextWriter? output = null, string? syntheticAssertion = null)
    {
        output ??= Console.Out;
        var location = new StackTrace(exception, true).GetFrames()
            .Select(frame => (Method: frame.GetMethod(), Line: frame.GetFileLineNumber()))
            .Where(frame => frame.Method is not null)
            .Take(6)
            .Select(frame => $"{frame.Method!.DeclaringType?.Name}.{frame.Method.Name}:{frame.Line}");
        var text = $"{level.ToString().ToUpperInvariant()} {stage}: {exception.GetType().FullName} " +
            $"(HRESULT=0x{exception.HResult:X8}; frames={string.Join(" <- ", location)})";
        // Explicit opt-in only for assertions constructed from isolated
        // synthetic fixtures, never an arbitrary caught exception message.
        if (syntheticAssertion is not null)
            text += ": " + syntheticAssertion.Replace('\r', ' ').Replace('\n', ' ');
        output.WriteLine(text);
    }
}
