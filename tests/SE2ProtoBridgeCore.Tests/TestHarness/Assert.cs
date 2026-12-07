namespace SE2ProtoBridgeCore.Tests;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;

internal sealed class TestAssertionException(string message, Exception? innerException = null)
    : Exception(message, innerException);

internal static class Record
{
    public static Exception? Exception(Action testCode)
    {
        ArgumentNullException.ThrowIfNull(testCode);
        try
        {
            testCode();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    public static Exception? Exception(Func<object?> testCode)
    {
        ArgumentNullException.ThrowIfNull(testCode);
        try
        {
            _ = testCode();
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }
}

internal static class Assert
{
    public static void True(bool condition, string? userMessage = null)
    {
        if (!condition)
        {
            throw new TestAssertionException(userMessage ?? "Assert.True() Failure: Expected True, Actual False.");
        }
    }

    public static void False(bool condition, string? userMessage = null)
    {
        if (condition)
        {
            throw new TestAssertionException(userMessage ?? "Assert.False() Failure: Expected False, Actual True.");
        }
    }

    public static void Null(object? value)
    {
        if (value is not null)
        {
            throw new TestAssertionException($"Assert.Null() Failure: Expected null, Actual '{value}'.");
        }
    }

    public static void NotNull([NotNull] object? value)
    {
        if (value is null)
        {
            throw new TestAssertionException("Assert.NotNull() Failure: Value is null.");
        }
    }

    public static void Equal<T>(T expected, T actual)
    {
        if (AreEqual(expected, actual))
        {
            return;
        }

        throw new TestAssertionException($"Assert.Equal() Failure:\nExpected: {FormatValue(expected)}\nActual:   {FormatValue(actual)}");
    }

    public static void NotSame(object? expected, object? actual)
    {
        if (ReferenceEquals(expected, actual))
        {
            throw new TestAssertionException("Assert.NotSame() Failure: Values are the same reference.");
        }
    }

    public static T IsType<T>(object? value)
    {
        if (value is null || value.GetType() != typeof(T))
        {
            throw new TestAssertionException(
                $"Assert.IsType() Failure: Expected exact type '{typeof(T).FullName}', Actual '{value?.GetType().FullName ?? "null"}'.");
        }

        return (T)value;
    }

    public static T Single<T>(IEnumerable<T> collection)
    {
        NotNull(collection);
        using var e = collection.GetEnumerator();
        if (!e.MoveNext())
        {
            throw new TestAssertionException("Assert.Single() Failure: The collection was empty.");
        }

        var first = e.Current;
        if (e.MoveNext())
        {
            throw new TestAssertionException("Assert.Single() Failure: The collection contained more than one element.");
        }

        return first;
    }

    public static object? Single(IEnumerable collection)
    {
        NotNull(collection);
        var e = collection.GetEnumerator();
        try
        {
            if (!e.MoveNext())
            {
                throw new TestAssertionException("Assert.Single() Failure: The collection was empty.");
            }

            var first = e.Current;
            if (e.MoveNext())
            {
                throw new TestAssertionException("Assert.Single() Failure: The collection contained more than one element.");
            }

            return first;
        }
        finally
        {
            (e as IDisposable)?.Dispose();
        }
    }

    public static void Empty(IEnumerable collection)
    {
        NotNull(collection);
        var e = collection.GetEnumerator();
        try
        {
            if (e.MoveNext())
            {
                throw new TestAssertionException($"Assert.Empty() Failure: Collection was not empty (first element: {FormatValue(e.Current)}).");
            }
        }
        finally
        {
            (e as IDisposable)?.Dispose();
        }
    }

    public static void All<T>(IEnumerable<T> collection, Action<T> action)
    {
        NotNull(collection);
        ArgumentNullException.ThrowIfNull(action);

        var index = 0;
        foreach (var item in collection)
        {
            try
            {
                action(item);
            }
            catch (Exception ex)
            {
                throw new TestAssertionException($"Assert.All() Failure at index {index}: {ex.Message}", ex);
            }

            index++;
        }
    }

    public static void Contains(string expectedSubstring, string? actualString, StringComparison comparisonType = StringComparison.Ordinal)
    {
        if (actualString is null || !actualString.Contains(expectedSubstring, comparisonType))
        {
            throw new TestAssertionException(
                $"Assert.Contains() Failure: Substring not found.\nExpected: {FormatValue(expectedSubstring)}\nActual:   {FormatValue(actualString)}");
        }
    }

    public static void Contains<T>(IEnumerable<T> collection, Predicate<T> filter)
    {
        NotNull(collection);
        ArgumentNullException.ThrowIfNull(filter);

        foreach (var item in collection)
        {
            if (filter(item))
            {
                return;
            }
        }

        throw new TestAssertionException("Assert.Contains() Failure: No matching item found in collection.");
    }

    public static void DoesNotContain(string expectedSubstring, string? actualString, StringComparison comparisonType = StringComparison.Ordinal)
    {
        if (actualString is not null && actualString.Contains(expectedSubstring, comparisonType))
        {
            throw new TestAssertionException(
                $"Assert.DoesNotContain() Failure: Unexpected substring found.\nNot expected: {FormatValue(expectedSubstring)}\nActual:       {FormatValue(actualString)}");
        }
    }

    public static void StartsWith(string expectedStartString, string? actualString, StringComparison comparisonType = StringComparison.Ordinal)
    {
        if (actualString is null || !actualString.StartsWith(expectedStartString, comparisonType))
        {
            throw new TestAssertionException(
                $"Assert.StartsWith() Failure:\nExpected start: {FormatValue(expectedStartString)}\nActual:         {FormatValue(actualString)}");
        }
    }

    public static TException Throws<TException>(Action testCode) where TException : Exception
    {
        ArgumentNullException.ThrowIfNull(testCode);
        try
        {
            testCode();
        }
        catch (Exception ex)
        {
            if (ex.GetType() == typeof(TException))
            {
                return (TException)ex;
            }

            throw new TestAssertionException(
                $"Assert.Throws() Failure: Expected exact type '{typeof(TException).FullName}', Actual '{ex.GetType().FullName}': {ex.Message}",
                ex);
        }

        throw new TestAssertionException($"Assert.Throws() Failure: No exception was thrown. Expected '{typeof(TException).FullName}'.");
    }

    public static TException Throws<TException>(Func<object?> testCode) where TException : Exception
    {
        ArgumentNullException.ThrowIfNull(testCode);
        return Throws<TException>(() => { _ = testCode(); });
    }

    public static TException ThrowsAny<TException>(Action testCode) where TException : Exception
    {
        ArgumentNullException.ThrowIfNull(testCode);
        try
        {
            testCode();
        }
        catch (TException ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            throw new TestAssertionException(
                $"Assert.ThrowsAny() Failure: Expected assignable to '{typeof(TException).FullName}', Actual '{ex.GetType().FullName}': {ex.Message}",
                ex);
        }

        throw new TestAssertionException($"Assert.ThrowsAny() Failure: No exception was thrown. Expected '{typeof(TException).FullName}'.");
    }

    public static TException ThrowsAny<TException>(Func<object?> testCode) where TException : Exception
    {
        ArgumentNullException.ThrowIfNull(testCode);
        return ThrowsAny<TException>(() => { _ = testCode(); });
    }

    public static async Task<TException> ThrowsAsync<TException>(Func<Task> testCode) where TException : Exception
    {
        ArgumentNullException.ThrowIfNull(testCode);
        try
        {
            await testCode().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (ex.GetType() == typeof(TException))
            {
                return (TException)ex;
            }

            throw new TestAssertionException(
                $"Assert.ThrowsAsync() Failure: Expected exact type '{typeof(TException).FullName}', Actual '{ex.GetType().FullName}': {ex.Message}",
                ex);
        }

        throw new TestAssertionException($"Assert.ThrowsAsync() Failure: No exception was thrown. Expected '{typeof(TException).FullName}'.");
    }

    public static async Task<TException> ThrowsAnyAsync<TException>(Func<Task> testCode) where TException : Exception
    {
        ArgumentNullException.ThrowIfNull(testCode);
        try
        {
            await testCode().ConfigureAwait(false);
        }
        catch (TException ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            throw new TestAssertionException(
                $"Assert.ThrowsAnyAsync() Failure: Expected assignable to '{typeof(TException).FullName}', Actual '{ex.GetType().FullName}': {ex.Message}",
                ex);
        }

        throw new TestAssertionException($"Assert.ThrowsAnyAsync() Failure: No exception was thrown. Expected '{typeof(TException).FullName}'.");
    }

    private static bool AreEqual<T>(T expected, T actual)
    {
        if (ReferenceEquals(expected, actual))
        {
            return true;
        }

        if (expected is null || actual is null)
        {
            return false;
        }

        if (expected is not string && actual is not string && expected is IEnumerable expSeq && actual is IEnumerable actSeq)
        {
            var e1 = expSeq.GetEnumerator();
            var e2 = actSeq.GetEnumerator();
            try
            {
                while (true)
                {
                    var m1 = e1.MoveNext();
                    var m2 = e2.MoveNext();
                    if (m1 != m2)
                    {
                        return false;
                    }

                    if (!m1)
                    {
                        return true;
                    }

                    if (!AreEqual(e1.Current, e2.Current))
                    {
                        return false;
                    }
                }
            }
            finally
            {
                (e1 as IDisposable)?.Dispose();
                (e2 as IDisposable)?.Dispose();
            }
        }

        return EqualityComparer<T>.Default.Equals(expected, actual);
    }

    private static string FormatValue(object? value) =>
        value switch
        {
            null => "<null>",
            string s => $"\"{s}\"",
            byte[] bytes => $"byte[{bytes.Length}] {{{string.Join(", ", bytes)}}}",
            _ => value.ToString() ?? value.GetType().Name,
        };
}
