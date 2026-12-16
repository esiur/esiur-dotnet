using System;
using System.Runtime.CompilerServices;

namespace Esiur.Core;

/// <summary>
/// A stack overflow ends the process and cannot be caught, so code whose depth others decide asks
/// before it goes deeper.
/// </summary>
internal static class ExecutionStack
{
    /// <summary>Whether the thread has the stack left that the runtime asks for an average call.</summary>
    internal static bool HasRoom()
    {
        try
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            return true;
        }
        catch (InsufficientExecutionStackException)
        {
            return false;
        }
    }
}
