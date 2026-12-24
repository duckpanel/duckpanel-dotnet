using System.Runtime.CompilerServices;

public static class Probe
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Call(bool framework) => Throw(framework);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Throw(bool framework)
    {
        if (framework) System.ArgumentNullException.ThrowIfNull((object)null);
        throw new System.Exception();
    }
}
