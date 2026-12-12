using System.Text.RegularExpressions;
using Mono.Cecil;

namespace MyProject.Architecture.Tests;

/// <summary>
/// Scans compiled IL with Mono.Cecil for references to methods. NetArchTest resolves dependencies
/// per type, which cannot tell one member of a widely used type from another; this finds the
/// types or methods that reference a specific method.
/// </summary>
internal static partial class IlScanner
{
    /// <summary>
    /// Returns the outermost declaring type of every type in the assembly with an instruction
    /// whose operand is a method matching <paramref name="isTarget"/>. Every operand kind counts,
    /// not just calls: an EF Core query references members through <c>ldtoken</c> in its
    /// expression tree. Compiler-generated nested types (async state machines, closures) are
    /// folded into their declaring type, so a reference hidden in a lambda still counts.
    /// </summary>
    /// <param name="assemblyPath">The path of the assembly to scan.</param>
    /// <param name="isTarget">Whether a referenced method is one of the methods searched for.</param>
    /// <returns>The distinct full names of the referencing outermost types.</returns>
    public static IReadOnlyList<string> FindTypesReferencing(string assemblyPath, Func<MethodReference, bool> isTarget)
    {
        using var module = ModuleDefinition.ReadModule(assemblyPath);

        return module.GetTypes()
            .Where(type => type.Methods
                .Where(m => m.HasBody)
                .SelectMany(m => m.Body.Instructions)
                .Any(i => i.Operand is MethodReference method && isTarget(method)))
            .Select(type =>
            {
                var outermost = type;
                while (outermost.DeclaringType is not null)
                {
                    outermost = outermost.DeclaringType;
                }

                return outermost.FullName;
            })
            .Distinct()
            .ToList();
    }

    /// <summary>
    /// Returns every method in the assembly with an instruction whose operand is a method matching
    /// <paramref name="isTarget"/>, named as written in source: <c>Namespace.Type.Method</c>. Every
    /// operand kind counts, as in <see cref="FindTypesReferencing"/>. Compiler-generated code is
    /// mapped back to the method it was written in: an async or iterator state machine to its
    /// method, and a lambda or local function (async or not, in a closure class or not) to the
    /// method that contains it.
    /// </summary>
    /// <param name="assemblyPath">The path of the assembly to scan.</param>
    /// <param name="isTarget">Whether a referenced method is one of the methods searched for.</param>
    /// <returns>The distinct names of the referencing source methods.</returns>
    public static IReadOnlyList<string> FindMethodsReferencing(string assemblyPath, Func<MethodReference, bool> isTarget)
    {
        using var module = ModuleDefinition.ReadModule(assemblyPath);

        return module.GetTypes()
            .SelectMany(type => type.Methods)
            .Where(m => m.HasBody && m.Body.Instructions.Any(i => i.Operand is MethodReference method && isTarget(method)))
            .Select(SourceMethodName)
            .Distinct()
            .ToList();
    }

    /// <summary>
    /// Returns every method in the assembly that loads a string literal matching
    /// <paramref name="isTarget"/>, named as written in source like <see cref="FindMethodsReferencing"/>.
    /// The compiler folds concatenated constants into one literal, so a log message template split over
    /// several lines is matched as a whole.
    /// </summary>
    /// <param name="assemblyPath">The path of the assembly to scan.</param>
    /// <param name="isTarget">Whether a loaded string literal is one of the literals searched for.</param>
    /// <returns>The distinct names of the source methods that load a matching literal.</returns>
    public static IReadOnlyList<string> FindMethodsLoadingString(string assemblyPath, Func<string, bool> isTarget)
    {
        using var module = ModuleDefinition.ReadModule(assemblyPath);

        return module.GetTypes()
            .SelectMany(type => type.Methods)
            .Where(m => m.HasBody && m.Body.Instructions.Any(i => i.Operand is string literal && isTarget(literal)))
            .Select(SourceMethodName)
            .Distinct()
            .ToList();
    }

    /// <summary>
    /// The full name of the method's declaring type without generic arguments, for example
    /// <c>Microsoft.AspNetCore.Identity.RoleManager`1</c>.
    /// </summary>
    public static string DeclaringTypeName(MethodReference method) => method.DeclaringType.GetElementType().FullName;

    /// <summary>
    /// Maps a method to the source method it was compiled from. Roslyn names generated code after
    /// that method: a state machine type <c>&lt;Method&gt;d__4</c> (or <c>&lt;&lt;Method&gt;b__4_0&gt;d</c>
    /// for an async lambda), a lambda <c>&lt;Method&gt;b__4_0</c> and a local function
    /// <c>&lt;Method&gt;g__Local|4_0</c>. Closure classes (<c>&lt;&gt;c</c>,
    /// <c>&lt;&gt;c__DisplayClass4_0</c>) only hold such methods and are skipped. A top-level type whose
    /// name starts with <c>&lt;</c>, such as a source-generated file-local type, is kept as it is.
    /// </summary>
    private static string SourceMethodName(MethodDefinition method)
    {
        var name = method.Name;
        var type = method.DeclaringType;

        while (type.Name.StartsWith('<') && type.DeclaringType is not null)
        {
            var stateMachine = StateMachineTypeName().Match(type.Name);
            if (stateMachine.Success)
            {
                name = stateMachine.Groups["method"].Value;
            }

            type = type.DeclaringType;
        }

        var generatedMethod = GeneratedMethodName().Match(name);
        if (generatedMethod.Success)
        {
            name = generatedMethod.Groups["method"].Value;
        }

        return $"{type.FullName}.{name}";
    }

    [GeneratedRegex("^<(?<method>.+)>d(__.*)?$")]
    private static partial Regex StateMachineTypeName();

    [GeneratedRegex("^<(?<method>[^>]+)>[bg]__")]
    private static partial Regex GeneratedMethodName();
}
