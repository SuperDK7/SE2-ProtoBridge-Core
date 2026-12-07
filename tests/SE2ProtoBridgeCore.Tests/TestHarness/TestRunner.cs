namespace SE2ProtoBridgeCore.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

internal sealed record TestCase(
    Type TestClass,
    MethodInfo Method,
    object?[] Arguments,
    string DisplayName,
    string? CollectionName);

internal sealed record TestFailure(string DisplayName, Exception Exception);

internal static class TestRunner
{
    public static async Task<int> RunAsync(Assembly assembly, string? filter)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        var sw = Stopwatch.StartNew();
        var nonParallelCollections = DiscoverNonParallelCollections(assembly);
        var cases = DiscoverTestCases(assembly, filter);
        if (cases.Count == 0)
        {
            Console.Error.WriteLine(string.IsNullOrWhiteSpace(filter)
                ? "No tests were discovered."
                : $"No tests matched filter '{filter}'.");
            return 1;
        }

        var passed = 0;
        var failures = new ConcurrentQueue<TestFailure>();

        // Group classes: non-parallel collections run sequentially inside each collection group;
        // independent classes run in parallel across classes (methods within each class stay sequential).
        var groups = cases
            .GroupBy(c => c.CollectionName is not null && nonParallelCollections.Contains(c.CollectionName)
                ? $"collection:{c.CollectionName}"
                : $"class:{c.TestClass.FullName}", StringComparer.Ordinal)
            .ToArray();

        var tasks = groups.Select(group => Task.Run(async () =>
        {
            foreach (var testCase in group)
            {
                var failure = await ExecuteCaseAsync(testCase).ConfigureAwait(false);
                if (failure is null)
                {
                    Interlocked.Increment(ref passed);
                }
                else
                {
                    failures.Enqueue(failure);
                }
            }
        }));

        await Task.WhenAll(tasks).ConfigureAwait(false);
        sw.Stop();

        var failureList = failures.OrderBy(f => f.DisplayName, StringComparer.Ordinal).ToList();
        foreach (var failure in failureList)
        {
            Console.Error.WriteLine($"  Failed {failure.DisplayName}");
            Console.Error.WriteLine($"  Error: {failure.Exception.GetType().Name}: {failure.Exception.Message}");
            if (!string.IsNullOrWhiteSpace(failure.Exception.StackTrace))
            {
                Console.Error.WriteLine(failure.Exception.StackTrace);
            }
        }

        var total = passed + failureList.Count;
        var status = failureList.Count == 0 ? "Passed!" : "Failed!";
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{status}  - Failed: {failureList.Count,5}, Passed: {passed,5}, Skipped: {0,5}, Total: {total,5}, Duration: {sw.Elapsed.TotalSeconds:0.##} s - {assembly.GetName().Name}.dll"));

        return failureList.Count == 0 ? 0 : 1;
    }

    private static HashSet<string> DiscoverNonParallelCollections(Assembly assembly)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in assembly.GetTypes())
        {
            var def = type.GetCustomAttribute<CollectionDefinitionAttribute>();
            if (def is not null && def.DisableParallelization)
            {
                set.Add(def.Name);
            }
        }

        return set;
    }

    private static List<TestCase> DiscoverTestCases(Assembly assembly, string? filter)
    {
        var filterClauses = string.IsNullOrWhiteSpace(filter)
            ? null
            : filter.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var discovered = new List<TestCase>();
        var testTypes = assembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && t.IsPublic)
            .OrderBy(t => t.FullName, StringComparer.Ordinal);

        foreach (var type in testTypes)
        {
            var collectionName = type.GetCustomAttribute<CollectionAttribute>()?.Name;
            var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .OrderBy(m => m.Name, StringComparer.Ordinal);

            foreach (var method in methods)
            {
                var isFact = method.GetCustomAttribute<FactAttribute>() is not null;
                var isTheory = method.GetCustomAttribute<TheoryAttribute>() is not null;
                if (!isFact && !isTheory)
                {
                    continue;
                }

                var baseName = $"{type.FullName}.{method.Name}";
                if (filterClauses is not null && !MatchesFilter(baseName, filterClauses))
                {
                    continue;
                }

                if (isFact)
                {
                    discovered.Add(new TestCase(type, method, [], baseName, collectionName));
                    continue;
                }

                foreach (var inline in method.GetCustomAttributes<InlineDataAttribute>())
                {
                    var args = inline.Data;
                    discovered.Add(new TestCase(type, method, args, FormatDisplayName(baseName, args), collectionName));
                }

                foreach (var memberData in method.GetCustomAttributes<MemberDataAttribute>())
                {
                    foreach (var row in ReadMemberData(type, memberData.MemberName))
                    {
                        discovered.Add(new TestCase(type, method, row, FormatDisplayName(baseName, row), collectionName));
                    }
                }
            }
        }

        return discovered;
    }

    private static bool MatchesFilter(string fullName, string[] clauses)
    {
        foreach (var clause in clauses)
        {
            var needle = clause.Contains('~', StringComparison.Ordinal)
                ? clause[(clause.IndexOf('~', StringComparison.Ordinal) + 1)..]
                : clause;
            if (fullName.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<object?[]> ReadMemberData(Type testType, string memberName)
    {
        const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy;
        object? raw = null;
        if (testType.GetMethod(memberName, Flags, binder: null, Type.EmptyTypes, modifiers: null) is { } method)
        {
            raw = method.Invoke(null, null);
        }
        else if (testType.GetProperty(memberName, Flags) is { } prop)
        {
            raw = prop.GetValue(null);
        }
        else if (testType.GetField(memberName, Flags) is { } field)
        {
            raw = field.GetValue(null);
        }
        else
        {
            throw new InvalidOperationException($"MemberData '{memberName}' was not found on '{testType.FullName}'.");
        }

        if (raw is not IEnumerable<object?[]> rows)
        {
            throw new InvalidOperationException($"MemberData '{memberName}' on '{testType.FullName}' did not return IEnumerable<object?[]>.");
        }

        return rows;
    }

    private static string FormatDisplayName(string baseName, object?[] args)
    {
        if (args.Length == 0)
        {
            return baseName;
        }

        var parts = args.Select(a => a switch
        {
            null => "null",
            string s => $"\"{s.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)}\"",
            _ => Convert.ToString(a, CultureInfo.InvariantCulture) ?? a.GetType().Name,
        });
        return $"{baseName}({string.Join(", ", parts)})";
    }

    private static async Task<TestFailure?> ExecuteCaseAsync(TestCase testCase)
    {
        object? instance = null;
        try
        {
            instance = testCase.Method.IsStatic ? null : Activator.CreateInstance(testCase.TestClass);
            var result = testCase.Method.Invoke(instance, testCase.Arguments);
            if (result is Task task)
            {
                await task.ConfigureAwait(false);
            }
            else if (result is ValueTask valueTask)
            {
                await valueTask.ConfigureAwait(false);
            }

            return null;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            return new TestFailure(testCase.DisplayName, ex.InnerException);
        }
        catch (Exception ex)
        {
            return new TestFailure(testCase.DisplayName, ex);
        }
        finally
        {
            if (instance is IAsyncDisposable asyncDisposable)
            {
                try { await asyncDisposable.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            else if (instance is IDisposable disposable)
            {
                try { disposable.Dispose(); } catch { }
            }
        }
    }
}
