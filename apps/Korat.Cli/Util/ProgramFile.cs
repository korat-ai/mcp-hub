using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Korat.Cli.Util;

/// <summary>
/// A released korat is a single file, and .NET reads each part of the program from it when the part
/// is first needed.
/// </summary>
internal static class ProgramFile
{
    /// <summary>
    /// Where korat runs from, when it is a program of its own. <see langword="null"/>: .NET has started it from
    /// a .dll, and neither the program at <paramref name="processPath"/> nor the files beside it belong to korat.
    /// </summary>
    /// <param name="processPath"><see cref="Environment.ProcessPath"/>, which on Windows has the case that somebody typed.</param>
    public static string? Own(string? processPath) =>
        string.IsNullOrEmpty(processPath) ||
        string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase) ? null : processPath;

    /// <summary>
    /// Loads the whole program now. An update replaces the file while korat runs, and the parts that
    /// are still missing then would not be found in the new one.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "A reference that the trimmer has removed is one that nothing needs.")]
    public static void LoadAll()
    {
        _ = Environment.ProcessPath; // .NET keeps the answer. Linux has none once the file is replaced.

        var known = new HashSet<string?>();
        // No other part refers to this one: .NET looks for it when it describes an exception.
        var next = new Stack<AssemblyName>([new("System.Diagnostics.StackTrace"), typeof(ProgramFile).Assembly.GetName()]);
        while (next.TryPop(out var name))
        {
            if (!known.Add(name.Name)) continue;
            try
            {
                foreach (var reference in Assembly.Load(name).GetReferencedAssemblies()) next.Push(reference);
            }
            catch (IOException)
            {
                // It is not a part of this program, so nothing can need it later either.
            }
        }
    }
}
