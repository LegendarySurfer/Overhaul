using System.IO;
using System.Text;

namespace Overhaul.Services;

/// <summary>
/// Guardar un archivo sin que un corte lo deje roto: se escribe entero en «&lt;nombre&gt;.part», se fuerza al disco (en un USB,
/// Windows puede tener lo escrito aún en memoria) y solo entonces sustituye al bueno. Si el bueno está ocupado un momento
/// (un antivirus, una copia de seguridad), se reintenta.
/// </summary>
internal static class SafeFile
{
    private const int Attempts = 3;
    private static readonly TimeSpan Wait = TimeSpan.FromMilliseconds(250);

    /// <summary>Lanza IOException o UnauthorizedAccessException si no se puede guardar.</summary>
    public static void WriteAllText(string path, string text, Encoding encoding)
    {
        var partial = path + ".part";
        using (var stream = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(encoding.GetPreamble());
            stream.Write(encoding.GetBytes(text));
            stream.Flush(flushToDisk: true);
        }
        Retry(() => File.Move(partial, path, overwrite: true));
    }

    /// <summary>Lo hace y, si el archivo está ocupado, lo vuelve a intentar un par de veces.</summary>
    public static T Retry<T>(Func<T> action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && ex is not FileNotFoundException &&
                                       ex is not DirectoryNotFoundException && attempt < Attempts)
            {
                Thread.Sleep(Wait);
            }
        }
    }

    public static void Retry(Action action) => Retry(() =>
    {
        action();
        return true;
    });
}
