using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Overhaul.Services;

/// <summary>Cómo de grave es la nota de una opción: decide su color.</summary>
public enum NoteKind { Info, Warning, Danger }

/// <summary>
/// Una opción que se elige de una lista (dónde guardar la imagen, un disco, un firmware, un sistema…): su texto, una nota
/// (por qué no se puede elegir, o algo que hay que saber) y si está elegida. Solo una de cada lista: al elegir una, la
/// lista desmarca las demás (ver selected).
/// </summary>
public sealed class Choice(string title, string detail, string tags, string note, NoteKind noteKind, bool canSelect,
    object source, Action<Choice> selected) : INotifyPropertyChanged
{
    private bool _isSelected;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Title { get; } = title;
    public string Detail { get; } = detail;

    /// <summary>Etiquetas cortas a la derecha: «Windows», «Overhaul»…</summary>
    public string Tags { get; } = tags;
    public bool HasTags => Tags.Length > 0;
    public string Note { get; private set; } = note;
    public bool HasNote => Note.Length > 0;
    public NoteKind NoteKind { get; private set; } = noteKind;
    public bool CanSelect { get; } = canSelect;

    /// <summary>Lo que representa: un disco, una partición, un firmware…</summary>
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

    /// <summary>Cambia la nota cuando se sabe algo más (el chip de la placa, por ejemplo).</summary>
    public void SetNote(string note, NoteKind kind)
    {
        if (Note == note && NoteKind == kind) return;
        Note = note;
        NoteKind = kind;
        Notify(nameof(Note));
        Notify(nameof(HasNote));
        Notify(nameof(NoteKind));
        Notify(nameof(SpokenName));
    }

    /// <summary>Lo que lee el Narrador: el título, los detalles y la nota.</summary>
    public string SpokenName => string.Join(". ", new[] { Title, Detail, Tags, Note }.Where(p => p.Length > 0));

    private void Notify([CallerMemberName] string name = "") => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
