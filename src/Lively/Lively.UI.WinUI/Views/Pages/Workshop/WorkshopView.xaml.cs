using Lively.Common.Services;
using Lively.UI.Shared.ViewModels;
using Lively.UI.WinUI.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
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

        /// <summary>
        /// Opens the configuration dialog. It is bound to the page's own view model, so whatever
        /// the user changes is already live; the Save command only flushes it to disk.
        /// </summary>
        private async void OnSettingsClick(object sender, RoutedEventArgs e)
        {
            if (DataContext is not WorkshopViewModel vm)
                return;

            var i18n = App.Services.GetRequiredService<IResourceService>();
            var dialog = new ContentDialog()
            {
                Title = i18n.GetString("WorkshopSettingsTitle/Text"),
                Content = new WorkshopSettingsView { DataContext = vm },
                PrimaryButtonText = i18n.GetString("WorkshopSettingsSave/Content"),
                CloseButtonText = i18n.GetString("WorkshopSettingsCancel/Content"),
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = this.XamlRoot,
            };

            if (await dialog.ShowAsyncQueue() == ContentDialogResult.Primary && vm.SaveSettingsCommand.CanExecute(null))
                await vm.SaveSettingsCommand.ExecuteAsync(null);
        }
    }
}
