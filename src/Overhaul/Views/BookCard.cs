using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace Overhaul.Views;

/// <summary>
/// La ficha de un libro de la biblioteca. Es un Border que el Narrador lee como elemento de la lista, con su nombre
/// (AutomationProperties.Name): a un Border normal se puede llegar con Tab, pero el Narrador no tiene nada que leer.
/// </summary>
public sealed class BookCard : Border
{
    protected override AutomationPeer OnCreateAutomationPeer() => new BookCardAutomationPeer(this);

    private sealed class BookCardAutomationPeer(BookCard owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;
        protected override string GetClassNameCore() => nameof(BookCard);
        protected override bool IsControlElementCore() => true;
        protected override bool IsContentElementCore() => true;
    }
}
