using System;
using System.Collections.Generic;

// The runner supplies the production SetKnownNames method from AdminQoL.dll.
// No copy of its implementation belongs in this regression suite.
internal static class KnowledgeRegression
{
    internal static void Run(Func<ISet<string>, IEnumerable<string?>, bool, int> apply)
    {
        HashSet<string> ordinal = new(StringComparer.Ordinal) { "existing", "a" };
        string?[] discoveries = { null, "", " \t", "a", "b", "b", "B", "existing" };
        AssertCount(2, apply(ordinal, discoveries, true), "learn unique discoveries");
        AssertNames(ordinal, "existing", "a", "b", "B");
        AssertCount(0, apply(ordinal, discoveries, true), "repeat learn");

        HashSet<string> ignoreCase = new(StringComparer.OrdinalIgnoreCase) { "a" };
        string?[] aliases = { "A", "b", "B", " b ", null, "\t" };
        AssertCount(2, apply(ignoreCase, aliases, true), "use destination comparer");
        AssertNames(ignoreCase, "a", "b", " b ");
        AssertCount(0, apply(ignoreCase, aliases, true), "repeat case-insensitive learn");
        AssertCount(2, apply(ignoreCase, new[] { "A", "a", "B", "b" }, false), "unlearn aliases once");
        AssertNames(ignoreCase, " b ");

        string?[] removals = { "a", "a", "b", "b", "missing", null, " " };
        AssertCount(2, apply(ordinal, removals, false), "unlearn unique discoveries");
        AssertNames(ordinal, "existing", "B");
        AssertCount(0, apply(ordinal, removals, false), "repeat unlearn");

        HashSet<string> empty = new(StringComparer.Ordinal);
        AssertCount(0, apply(empty, new string?[] { null, "", " \t" }, true), "ignore blank discoveries");
        AssertCount(0, apply(empty, new[] { "missing", "missing" }, false), "unlearn missing discoveries");
        AssertNames(empty);
    }

    private static void AssertCount(int expected, int actual, string scenario)
    {
        if (actual != expected)
        {
            throw new InvalidOperationException($"Knowledge regression ({scenario}): expected {expected} changes, got {actual}.");
        }
    }

    private static void AssertNames(HashSet<string> actual, params string[] expected)
    {
        if (!actual.SetEquals(expected))
        {
            throw new InvalidOperationException($"Knowledge regression: expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}].");
        }
    }
}
