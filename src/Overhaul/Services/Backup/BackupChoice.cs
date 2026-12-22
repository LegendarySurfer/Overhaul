using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Overhaul.Services.Backup;

/// <summary>Cómo de grave es la nota de una opción: decide su color.</summary>
public enum NoteKind { Info, Warning, Danger }

/// <summary>
/// Una opción que se elige de una lista (dónde guardar la imagen, el disco de origen o el de destino): su texto, una nota
/// (por qué no se puede elegir, o algo que hay que saber) y si está elegida. Solo una de cada lista: al elegir una, la
/// lista desmarca las demás (ver selected).
/// </summary>
public sealed class BackupChoice(string title, string detail, string tags, string note, NoteKind noteKind, bool canSelect,
    object source, Action<BackupChoice> selected) : INotifyPropertyChanged
{
    private bool _isSelected;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Title { get; } = title;
    public string Detail { get; } = detail;

    /// <summary>Etiquetas cortas a la derecha: «Windows», «Overhaul»…</summary>
    public string Tags { get; } = tags;
    public bool HasTags => Tags.Length > 0;
    public string Note { get; } = note;
    public bool HasNote => Note.Length > 0;
    public NoteKind NoteKind { get; } = noteKind;
    public bool CanSelect { get; } = canSelect;

    /// <summary>Lo que representa: un BackupDisk o una BackupPartition.</summary>
    public object Source { get; } = source;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (value && !CanSelect) value = false;
            if (_isSelected == value) return;
            _isSelected = value;
            Notify();
            if (value) selected(this);
        }
    }

    /// <summary>Lo que lee el Narrador: el título, los detalles y la nota.</summary>
    public string SpokenName => string.Join(". ", new[] { Title, Detail, Tags, Note }.Where(p => p.Length > 0));

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
