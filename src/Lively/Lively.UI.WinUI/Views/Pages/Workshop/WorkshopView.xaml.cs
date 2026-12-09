using Lively.UI.Shared.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls;

namespace Lively.UI.WinUI.Views.Pages.Workshop
{
    public sealed partial class WorkshopView : Page
    {
        public WorkshopView()
        {
            this.InitializeComponent();
            this.DataContext = App.Services.GetRequiredService<WorkshopViewModel>();
        }
    }
}
