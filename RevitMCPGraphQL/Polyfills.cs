#if NETFRAMEWORK
// Enables C# 9 'init' accessors and records when targeting .NET Framework 4.8 (Revit 2024).
namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit { }
}
#endif
