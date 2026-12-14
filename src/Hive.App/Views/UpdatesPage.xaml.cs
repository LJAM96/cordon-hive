using Hive.App.Services;
using Hive.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Hive.App.Views;

public sealed partial class UpdatesPage : Page
{
    public UpdatesViewModel ViewModel => App.UpdatesViewModel;

    public UpdatesPage()
    {
        InitializeComponent();
        DataContext = ViewModel;
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.LoadCommand.ExecuteAsync(null);
    }

    /// <summary>
    /// Publish a Hive build: pick the folder scripts/package-installer.ps1 produced; the newest full package and the
    /// release feed are uploaded to the server, and every enrolled PC installs it when Hive isn't in use.
    /// </summary>
    private async void PublishHiveUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var feedResult = await ViewModel.GetHiveUpdateFeedAsync();
        var current = feedResult.Value?.CurrentVersion ?? "none";
        HiveReleaseFolder? release = null;

        var pathBox = new TextBox { PlaceholderText = @"e.g. C:\...\artifacts\installer\0.1.9", Header = "Release folder" };
        var browse = new Button { Content = "Folder…", VerticalAlignment = VerticalAlignment.Bottom };
        var pathRow = new Grid { ColumnSpacing = 8 };
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pathRow.Children.Add(pathBox);
        Grid.SetColumn(browse, 1);
        pathRow.Children.Add(browse);

        var detected = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var progressText = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var progressBar = new ProgressBar { Maximum = 1, Visibility = Visibility.Collapsed };

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Publish Hive Update",
            PrimaryButtonText = "Publish",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
            Content = new StackPanel
            {
                Spacing = 12,
                MinWidth = 460,
                Children =
                {
                    new TextBlock
                    {
                        TextWrapping = TextWrapping.Wrap,
                        Text = $"Currently published: {current}. Pick the folder scripts\\package-installer.ps1 created. " +
                               "Every PC downloads it and updates Hive and the agent the next time Hive isn't being used " +
                               "(Hive restarts itself briefly; forensic tools are never touched). Update the server first if this version needs it."
                    },
                    pathRow,
                    detected,
                    progressText,
                    progressBar
                }
            }
        };

        void Apply(string path)
        {
            (release, var error) = HiveReleaseFolder.Inspect(path, current);
            detected.Text = release?.Summary ?? error ?? string.Empty;
            dialog.IsPrimaryButtonEnabled = release is not null;
        }

        pathBox.LostFocus += (_, _) => Apply(pathBox.Text);
        browse.Click += async (_, _) =>
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            if (App.MainWindowInstance is { } window)
            {
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
            }

            if (await picker.PickSingleFolderAsync() is { } folder)
            {
                pathBox.Text = folder.Path;
                Apply(folder.Path);
            }
        };

        using var cancel = new CancellationTokenSource();
        string? failure = null;
        var published = false;
        dialog.PrimaryButtonClick += async (d, args) =>
        {
            if (release is null)
            {
                args.Cancel = true;
                return;
            }

            args.Cancel = true;
            var deferral = args.GetDeferral();
            d.IsPrimaryButtonEnabled = false;
            progressText.Visibility = progressBar.Visibility = Visibility.Visible;
            var progress = new Progress<(string Step, double Fraction)>(p =>
            {
                progressText.Text = $"{p.Step}… {p.Fraction:P0}";
                progressBar.Value = p.Fraction;
            });
            failure = await ViewModel.PublishHiveUpdateAsync(release.PackagePath, release.FeedPath, progress, cancel.Token);
            deferral.Complete();
            if (failure is null)
            {
                published = true;
                d.Hide();
            }
            else
            {
                progressText.Text = failure;
                d.IsPrimaryButtonEnabled = true;
            }
        };
        dialog.CloseButtonClick += (_, _) => cancel.Cancel();

        await dialog.ShowAsync();
        if (published && release is not null)
        {
            await new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = $"Hive {release.Version} published",
                Content = "PCs check for updates every 30 minutes and install it when Hive is idle or closed.",
                CloseButtonText = "OK"
            }.ShowAsync();
        }
    }

    private async void RevokeComponentReleaseButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null || ViewModel.SelectedComponentRelease is not { } release)
        {
            return;
        }

        var reasonBox = new TextBox
        {
            Header = "Revocation Reason",
            PlaceholderText = "Enter mandatory security or quality reason..."
        };
        var errorText = new TextBlock
        {
            Text = "A revocation reason is required.",
            Visibility = Visibility.Collapsed,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"]
        };

        var panel = new StackPanel { Spacing = 8, MinWidth = 360 };
        panel.Children.Add(new TextBlock
        {
            Text = $"Revoke signed component release {release.HeaderText}? Agents will stop installing this version.",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(reasonBox);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = "Revoke Signed Component Release",
            Content = panel,
            PrimaryButtonText = "Revoke Release",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        string? reason = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (string.IsNullOrWhiteSpace(reasonBox.Text))
            {
                errorText.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }

            reason = reasonBox.Text.Trim();
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary && reason is not null)
        {
            await ViewModel.RevokeSelectedComponentReleaseWithReasonAsync(reason);
        }
    }
}
