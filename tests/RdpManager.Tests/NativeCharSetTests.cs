using System.Reflection;
using System.Runtime.InteropServices;
using RdpManager.UI;

namespace RdpManager.Tests;

/// <summary>
/// Le funzioni di Windows con due versioni (…A ANSI e …W Unicode) si chiamano sempre nella versione W: .NET sceglie la A se
/// la dichiarazione non dice CharSet.Unicode, e le stringhe UTF-16 arrivano troncate. Così «--migra» arrivava al servizio
/// come «-» e il passaggio a marshmelloVPN non partiva mai.
/// </summary>
public class NativeCharSetTests
{
    [Fact]
    public void PInvoke_ConVersioneUnicode_LaUsanoSempre()
    {
        var wrong = new List<string>();
        foreach (var type in typeof(MainForm).Assembly.GetTypes())
        {
            foreach (var m in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (m.GetCustomAttribute<DllImportAttribute>() is not { } dll || dll.CharSet is CharSet.Unicode or CharSet.Auto)
                    continue;
                var entry = dll.EntryPoint ?? m.Name;
                if (entry.EndsWith('W') || !NativeLibrary.TryLoad(dll.Value, out var lib))
                    continue;
                try
                {
                    if (NativeLibrary.TryGetExport(lib, entry + "W", out _))
                        wrong.Add($"{type.FullName}.{m.Name} ({dll.Value}!{entry}: manca CharSet = CharSet.Unicode)");
                }
                finally
                {
                    NativeLibrary.Free(lib);
                }
            }
        }
        Assert.Empty(wrong);
    }
}