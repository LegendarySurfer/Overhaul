using System.Runtime.InteropServices;

namespace Overhaul.Services;

/// <summary>
/// Que el PC no se suspenda mientras dura una tarea larga (crear una imagen, clonar un disco). Va por hilo: se crea y se
/// cierra en el mismo hilo de la tarea.
/// </summary>
internal sealed class KeepAwake : IDisposable
{
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;

    private KeepAwake()
    {
        SetThreadExecutionState(EsContinuous | EsSystemRequired);
    }

    public static KeepAwake Start() => new();

    public void Dispose() => SetThreadExecutionState(EsContinuous);

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);
}
