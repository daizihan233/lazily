using Microsoft.UI.Xaml.Controls;

namespace Lively.UI.WinUI.Views.Pages.Workshop
{
    /// <summary>
    /// Everything that configures where items come from and how they are converted. It lives in a
    /// dialog so the workshop page itself only carries browsing, downloading and the item list.
    /// The DataContext is the page's WorkshopViewModel, so edits land on the same instance the
    /// list is bound to.
    /// </summary>
    public sealed partial class WorkshopSettingsView : UserControl
    {
        public WorkshopSettingsView()
        {
            this.InitializeComponent();
        }
    }
}
