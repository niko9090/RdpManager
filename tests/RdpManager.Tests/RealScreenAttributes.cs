using System.Drawing;
using System.Windows.Forms;

namespace RdpManager.Tests;

/// <summary>
/// Le prove che misurano le finestre sullo schermo vero hanno senso solo con uno schermo vero. Con la sessione di Windows
/// disconnessa (per esempio l'utente lavora da un altro dispositivo) lo schermo diventa quello finto di 640x480 e nessuna
/// finestra ci sta: le prove fallirebbero senza un difetto nel codice.
/// </summary>
internal static class RealScreen
{
    public const int MinWidth = 1024;
    public const int MinHeight = 700;

    /// <summary>Null con uno schermo vero; altrimenti il motivo per saltare la prova.</summary>
    public static string? SkipReason()
    {
        var area = Screen.PrimaryScreen?.WorkingArea ?? Rectangle.Empty;
        return area.Width >= MinWidth && area.Height >= MinHeight
            ? null
            : $"Serve uno schermo vero di almeno {MinWidth}x{MinHeight}: ora l'area di lavoro è {area.Width}x{area.Height} (sessione di Windows disconnessa?).";
    }
}

/// <summary>Fact saltato se lo schermo non è vero (vedi <see cref="RealScreen"/>).</summary>
public sealed class RealScreenFactAttribute : FactAttribute
{
    public RealScreenFactAttribute()
    {
        if (RealScreen.SkipReason() is { } reason)
            Skip = reason;
    }
}

/// <summary>Theory saltata se lo schermo non è vero (vedi <see cref="RealScreen"/>).</summary>
public sealed class RealScreenTheoryAttribute : TheoryAttribute
{
    public RealScreenTheoryAttribute()
    {
        if (RealScreen.SkipReason() is { } reason)
            Skip = reason;
    }
}
