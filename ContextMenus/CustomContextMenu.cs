using Avalonia.Controls;

namespace AssEmbly.DebuggerGUI.ContextMenus
{
    public abstract class CustomContextMenu : ContextMenu
    {
        protected sealed override Type StyleKeyOverride => typeof(ContextMenu);
    }
}
