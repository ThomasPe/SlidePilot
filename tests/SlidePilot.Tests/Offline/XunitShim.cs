// Minimal stand-in for the parts of xunit these tests use, plus a runner.
// Only compiled with -p:OfflineShim=true, for machines that cannot reach NuGet.
using System.Reflection;

namespace Xunit
{
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class FactAttribute : Attribute;

    public sealed class AssertException(string message) : Exception(message);

    public static class Assert
    {
        public static void True(bool condition, string? message = null)
        {
            if (!condition) throw new AssertException(message ?? "Expected true.");
        }

        public static void False(bool condition, string? message = null)
        {
            if (condition) throw new AssertException(message ?? "Expected false.");
        }

        public static void Equal<T>(T expected, T actual)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new AssertException($"Expected <{expected}>, got <{actual}>.");
        }

        public static void Equal<T>(IEnumerable<T> expected, IEnumerable<T> actual)
        {
            if (!expected.SequenceEqual(actual)) throw new AssertException($"Sequences differ: [{string.Join(", ", expected)}] vs [{string.Join(", ", actual)}].");
        }

        public static void NotEqual<T>(T expected, T actual)
        {
            if (EqualityComparer<T>.Default.Equals(expected, actual)) throw new AssertException($"Expected a value other than <{expected}>.");
        }

        public static void Null(object? value)
        {
            if (value is not null) throw new AssertException($"Expected null, got <{value}>.");
        }

        public static void NotNull(object? value)
        {
            if (value is null) throw new AssertException("Expected a value, got null.");
        }

        public static void Contains<T>(T expected, IEnumerable<T> collection)
        {
            if (!collection.Contains(expected)) throw new AssertException($"<{expected}> not found.");
        }

        public static void Contains(string expected, string actual)
        {
            if (!actual.Contains(expected, StringComparison.Ordinal)) throw new AssertException($"\"{expected}\" not found in \"{actual}\".");
        }

        public static void DoesNotContain<T>(T expected, IEnumerable<T> collection)
        {
            if (collection.Contains(expected)) throw new AssertException($"<{expected}> should not be present.");
        }

        public static void Empty<T>(IEnumerable<T> collection)
        {
            if (collection.Any()) throw new AssertException("Expected an empty collection.");
        }

        public static void InRange<T>(T actual, T low, T high) where T : IComparable<T>
        {
            if (actual.CompareTo(low) < 0 || actual.CompareTo(high) > 0) throw new AssertException($"<{actual}> is outside [{low}, {high}].");
        }

        public static T Throws<T>(Action action) where T : Exception
        {
            try
            {
                action();
            }
            catch (T ex)
            {
                return ex;
            }
            throw new AssertException($"Expected {typeof(T).Name}.");
        }

        public static async Task<T> ThrowsAsync<T>(Func<Task> action) where T : Exception
        {
            try
            {
                await action();
            }
            catch (T ex)
            {
                return ex;
            }
            throw new AssertException($"Expected {typeof(T).Name}.");
        }
    }
}

namespace SlidePilot.Tests.Offline
{
    public static class Runner
    {
        public static async Task<int> Main(string[] args)
        {
            string? filter = args.Length > 0 ? args[0] : null;
            int passed = 0, failed = 0;
            var tests = typeof(Runner).Assembly.GetTypes()
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .Where(m => m.GetCustomAttribute<Xunit.FactAttribute>() is not null)
                    .Select(m => (Type: t, Method: m)))
                .OrderBy(x => x.Type.Name).ThenBy(x => x.Method.Name);

            foreach (var (type, method) in tests)
            {
                string name = $"{type.Name}.{method.Name}";
                if (filter is not null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
                object? instance = null;
                try
                {
                    instance = Activator.CreateInstance(type);
                    if (method.Invoke(instance, null) is Task task) await task;
                    passed++;
                    Console.WriteLine($"  ok    {name}");
                }
                catch (Exception ex)
                {
                    failed++;
                    var inner = ex is TargetInvocationException { InnerException: not null } tie ? tie.InnerException! : ex;
                    Console.WriteLine($"  FAIL  {name}: {inner.GetType().Name}: {inner.Message}");
                    Console.WriteLine(inner.StackTrace);
                }
                finally
                {
                    (instance as IDisposable)?.Dispose();
                }
            }
            Console.WriteLine($"{passed} passed, {failed} failed.");
            return failed == 0 ? 0 : 1;
        }
    }
}
