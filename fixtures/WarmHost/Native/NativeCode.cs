using System.Runtime.InteropServices;

namespace WarmFixture;

/// <summary>Never called. Loading an assembly that can call native code is enough to rule out a warm process.</summary>
public static class NativeCode
{
    [DllImport("rmut-does-not-exist")]
    public static extern int Call();
}
