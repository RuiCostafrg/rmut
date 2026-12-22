using System.Runtime.InteropServices;

namespace WarmFixture;

/// <summary>The library is missing on purpose. Asking for it is enough to rule out a warm process.</summary>
public static class NativeCode
{
    [DllImport("rmut-does-not-exist")]
    public static extern int Call();
}
