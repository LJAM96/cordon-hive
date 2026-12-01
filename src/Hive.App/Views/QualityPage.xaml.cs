using Hive.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace Hive.App.Views;

public sealed partial class QualityPage : Page
{
    public QualityViewModel ViewModel => App.QualityViewModel;

    public QualityPage()
    {
        InitializeComponent();
        DataContext = ViewModel;
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.RefreshCommand.ExecuteAsync(null);
    }

    private async void CreateValidationRecordButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var productCombo = new ComboBox
        {
            Header = "Software Product",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        foreach (var prod in ViewModel.ProductChoices)
        {
            productCombo.Items.Add(new ComboBoxItem { Content = prod.Name, Tag = prod.ProductId });
        }
        if (productCombo.Items.Count > 0)
        {
            productCombo.SelectedIndex = 0;
        }

        var releaseCombo = new ComboBox
        {
            Header = "Software Release",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        foreach (var rel in ViewModel.ReleaseChoices)
        {
            releaseCombo.Items.Add(new ComboBoxItem
            {
                Content = $"{rel.VersionRaw} ({rel.ValidationReference})",
                Tag = rel.ReleaseId
            });
        }
        if (releaseCombo.Items.Count > 0)
        {
            releaseCombo.SelectedIndex = 0;
        }

        var intendedUseBox = new TextBox { Header = "Intended Use", PlaceholderText = "e.g. Digital triage & artifact parsing" };
        var scopeBox = new TextBox { Header = "Validation Scope", PlaceholderText = "e.g. NTFS / APFS disk parsing" };
        var limitationsBox = new TextBox { Header = "Method Limitations", PlaceholderText = "Known edge cases and limitations..." };
        var reportRefBox = new TextBox { Header = "Report Reference (Optional)", PlaceholderText = "e.g. QA-VAL-2026-04" };
        var moduleNameBox = new TextBox { Header = "Module Name (Optional)", PlaceholderText = "e.g. parser.dll" };
        var moduleVersionBox = new TextBox { Header = "Expected Module Version (Optional)", PlaceholderText = "e.g. 4.21.0" };
        var reviewDaysBox = new NumberBox
        {
            Header = "Review Interval (Days)",
            Minimum = 30,
            Maximum = 1095,
            Value = 365,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline
        };
        var errorText = CreateErrorBlock();

        var panel = new StackPanel { Spacing = 8, MinWidth = 420 };
        panel.Children.Add(productCombo);
        panel.Children.Add(releaseCombo);
        panel.Children.Add(intendedUseBox);
        panel.Children.Add(scopeBox);
        panel.Children.Add(limitationsBox);
        panel.Children.Add(reportRefBox);
        panel.Children.Add(moduleNameBox);
        panel.Children.Add(moduleVersionBox);
        panel.Children.Add(reviewDaysBox);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = "Create Validation Record",
            Content = new ScrollViewer { Content = panel, MaxHeight = 520 },
            PrimaryButtonText = "Create Record",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        dialog.PrimaryButtonClick += async (s, args) =>
        {
            var deferral = args.GetDeferral();
            s.IsPrimaryButtonEnabled = false;
            try
            {
                errorText.Visibility = Visibility.Collapsed;
                var productId = (productCombo.SelectedItem as ComboBoxItem)?.Tag is Guid pid ? pid : Guid.Empty;
                var releaseId = (releaseCombo.SelectedItem as ComboBoxItem)?.Tag is Guid rid ? rid : Guid.Empty;
                var days = double.IsNaN(reviewDaysBox.Value) ? 365 : (int)Math.Round(reviewDaysBox.Value);
                var err = await ViewModel.CreateValidationRecordAsync(
                    productId,
                    releaseId,
                    intendedUseBox.Text,
                    scopeBox.Text,
                    limitationsBox.Text,
                    reportRefBox.Text,
                    moduleNameBox.Text,
                    moduleVersionBox.Text,
                    days);
                if (err is not null)
                {
                    errorText.Text = err;
                    errorText.Visibility = Visibility.Visible;
                    args.Cancel = true;
                }
            }
            finally
            {
                s.IsPrimaryButtonEnabled = true;
                deferral.Complete();
            }
        };

        await dialog.ShowAsync();
    }

    private async void ReviewRecordButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null || ViewModel.SelectedRecord is not { } rec)
        {
            return;
        }

        var approveCheck = new CheckBox { Content = "Approve validation revision", IsChecked = true };
        var reasonBox = new TextBox { Header = "Review Rationale", PlaceholderText = "Enter independent QA review rationale..." };
        var errorText = CreateErrorBlock();

        var panel = new StackPanel { Spacing = 8, MinWidth = 360 };
        panel.Children.Add(new TextBlock { Text = rec.Headline, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(approveCheck);
        panel.Children.Add(reasonBox);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = "Review Validation Record",
            Content = panel,
            PrimaryButtonText = "Submit Review",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        bool? approveChoice = null;
        string? rationale = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (string.IsNullOrWhiteSpace(reasonBox.Text))
            {
                errorText.Text = "A review rationale is required.";
                errorText.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }

            approveChoice = approveCheck.IsChecked == true;
            rationale = reasonBox.Text.Trim();
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary && approveChoice.HasValue && rationale is not null)
        {
            await ViewModel.ReviewSelectedWithReasonAsync(approveChoice.Value, rationale);
        }
    }

    private async void WithdrawRecordButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null || ViewModel.SelectedRecord is not { } rec)
        {
            return;
        }

        var reasonBox = new TextBox { Header = "Withdrawal Reason", PlaceholderText = "Enter mandatory reason for withdrawing validation..." };
        var errorText = CreateErrorBlock();

        var panel = new StackPanel { Spacing = 8, MinWidth = 360 };
        panel.Children.Add(new TextBlock { Text = $"Withdraw {rec.Headline}?", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(reasonBox);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = "Withdraw Validation Record",
            Content = panel,
            PrimaryButtonText = "Withdraw",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        string? reason = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (string.IsNullOrWhiteSpace(reasonBox.Text))
            {
                errorText.Text = "A withdrawal reason is required.";
                errorText.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }

            reason = reasonBox.Text.Trim();
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary && reason is not null)
        {
            await ViewModel.WithdrawSelectedWithReasonAsync(reason);
        }
    }

    private static TextBlock CreateErrorBlock() =>
        new()
        {
            Visibility = Visibility.Collapsed,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"]
        };
}
