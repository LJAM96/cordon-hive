using Hive.App.ViewModels;
using Hive.Notifications;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace Hive.App.Views;

public sealed partial class NotificationsPage : Page
{
    public NotificationsViewModel ViewModel => App.NotificationsViewModel;

    public NotificationsPage()
    {
        InitializeComponent();
        DataContext = ViewModel;
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.LoadCommand.ExecuteAsync(null);
    }

    private async void MarkReadButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is NotificationItemViewModel item)
        {
            await ViewModel.MarkReadAsync(item);
        }
    }

    private async void AcknowledgeButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is NotificationItemViewModel item)
        {
            await ViewModel.AcknowledgeAsync(item);
        }
    }

    private async void CompleteButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is NotificationItemViewModel item)
        {
            await ViewModel.CompleteAsync(item);
        }
    }

    private void ToggleWidgetButton_Click(object sender, RoutedEventArgs e)
    {
        App.ToggleNotificationWidget();
    }

    private async void ComposeButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var titleBox = new TextBox
        {
            Header = "Title",
            PlaceholderText = "Concise notification headline"
        };
        AutomationProperties.SetName(titleBox, "Notification Title");

        var summaryBox = new TextBox
        {
            Header = "Safe Summary (non-sensitive)",
            PlaceholderText = "Brief safe summary suitable for toast and lock-screen previews",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 68
        };
        AutomationProperties.SetName(summaryBox, "Notification Safe Summary");

        var typeCombo = new ComboBox
        {
            Header = "Notification Type",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        foreach (var type in Enum.GetValues<NotificationType>())
        {
            typeCombo.Items.Add(new ComboBoxItem
            {
                Content = NotificationPresentation.GetTypeLabel(type.ToString()),
                Tag = type.ToString()
            });
        }
        typeCombo.SelectedIndex = 1; // Announcement default
        AutomationProperties.SetName(typeCombo, "Notification Type");

        var priorityCombo = new ComboBox
        {
            Header = "Priority",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        foreach (var priority in Enum.GetValues<NotificationPriority>())
        {
            priorityCombo.Items.Add(new ComboBoxItem { Content = priority.ToString(), Tag = priority.ToString() });
        }
        priorityCombo.SelectedIndex = 1; // Normal default
        AutomationProperties.SetName(priorityCombo, "Notification Priority");

        var targetTypeCombo = new ComboBox
        {
            Header = "Target Type",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        targetTypeCombo.Items.Add(new ComboBoxItem { Content = "All Users", Tag = nameof(NotificationTargetType.AllUsers) });
        targetTypeCombo.Items.Add(new ComboBoxItem { Content = "Specific User SIDs", Tag = nameof(NotificationTargetType.User) });
        targetTypeCombo.Items.Add(new ComboBoxItem { Content = "Specific Device UUIDs", Tag = nameof(NotificationTargetType.Device) });
        targetTypeCombo.Items.Add(new ComboBoxItem { Content = "Specific Site IDs", Tag = nameof(NotificationTargetType.Site) });
        targetTypeCombo.SelectedIndex = 0;
        AutomationProperties.SetName(targetTypeCombo, "Notification Target Type");

        var targetKeysBox = new TextBox
        {
            Header = "Target Keys (comma-separated)",
            PlaceholderText = "Not required when All Users is selected",
            IsEnabled = false
        };
        AutomationProperties.SetName(targetKeysBox, "Notification Target Keys");

        var pickerCombo = new ComboBox
        {
            Header = "Authorized Target Picker",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Visibility = Visibility.Collapsed
        };
        AutomationProperties.SetName(pickerCombo, "Authorized Notification Target Picker");

        var addTargetButton = new Button
        {
            Content = "Add Selected",
            VerticalAlignment = VerticalAlignment.Bottom,
            Visibility = Visibility.Collapsed
        };

        var pickerRow = new Grid { ColumnSpacing = 8 };
        pickerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pickerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(pickerCombo, 0);
        Grid.SetColumn(addTargetButton, 1);
        pickerRow.Children.Add(pickerCombo);
        pickerRow.Children.Add(addTargetButton);

        var audiencePreviewText = new TextBlock
        {
            Text = "Target Audience Preview: All active authenticated users.",
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            TextWrapping = TextWrapping.Wrap
        };
        AutomationProperties.SetName(audiencePreviewText, "Target Audience Preview");

        void UpdateAudiencePreview()
        {
            var selectedType = (targetTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? nameof(NotificationTargetType.AllUsers);
            if (string.Equals(selectedType, nameof(NotificationTargetType.AllUsers), StringComparison.Ordinal))
            {
                audiencePreviewText.Text = "Target Audience Preview: All active authenticated users across your authorized sites.";
                return;
            }

            var keys = targetKeysBox.Text
                .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (keys.Length == 0)
            {
                audiencePreviewText.Text = "Target Audience Preview: 0 keys entered (select from picker above or type IDs).";
                return;
            }

            var resolvedLabels = keys.Select(k =>
            {
                if (selectedType == nameof(NotificationTargetType.User))
                {
                    var u = ViewModel.CachedComposeUsers.FirstOrDefault(x => string.Equals(x.Username, k, StringComparison.OrdinalIgnoreCase) || x.UserId.ToString("D").Equals(k, StringComparison.OrdinalIgnoreCase));
                    return u is not null ? $"{u.DisplayName} ({k})" : k;
                }
                if (selectedType == nameof(NotificationTargetType.Device))
                {
                    var d = ViewModel.CachedComposeDevices.FirstOrDefault(x => x.DeviceId.ToString("D").Equals(k, StringComparison.OrdinalIgnoreCase));
                    return d is not null ? $"{d.Hostname} ({d.SiteId})" : k;
                }
                return k;
            });

            audiencePreviewText.Text = $"Target Audience Preview: {keys.Length} {selectedType} target(s) — {string.Join(", ", resolvedLabels)}";
        }

        void RefreshTargetPicker(string? selectedType)
        {
            pickerCombo.Items.Clear();
            var isAllUsers = string.Equals(selectedType, nameof(NotificationTargetType.AllUsers), StringComparison.Ordinal);
            pickerCombo.Visibility = isAllUsers ? Visibility.Collapsed : Visibility.Visible;
            addTargetButton.Visibility = isAllUsers ? Visibility.Collapsed : Visibility.Visible;

            if (isAllUsers)
            {
                return;
            }

            if (selectedType == nameof(NotificationTargetType.User))
            {
                foreach (var u in ViewModel.CachedComposeUsers)
                {
                    pickerCombo.Items.Add(new ComboBoxItem { Content = $"{u.DisplayName} ({u.Username})", Tag = u.Username });
                }
            }
            else if (selectedType == nameof(NotificationTargetType.Device))
            {
                foreach (var d in ViewModel.CachedComposeDevices)
                {
                    pickerCombo.Items.Add(new ComboBoxItem { Content = $"{d.Hostname} ({d.SiteId})", Tag = d.DeviceId.ToString("D") });
                }
            }
            else if (selectedType == nameof(NotificationTargetType.Site))
            {
                foreach (var s in ViewModel.CachedComposeSites)
                {
                    pickerCombo.Items.Add(new ComboBoxItem { Content = s, Tag = s });
                }
            }

            if (pickerCombo.Items.Count > 0)
            {
                pickerCombo.SelectedIndex = 0;
            }
        }

        addTargetButton.Click += (_, _) =>
        {
            if ((pickerCombo.SelectedItem as ComboBoxItem)?.Tag is string token && !string.IsNullOrWhiteSpace(token))
            {
                var existing = targetKeysBox.Text
                    .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToList();
                if (!existing.Any(e => string.Equals(e, token, StringComparison.OrdinalIgnoreCase)))
                {
                    existing.Add(token);
                    targetKeysBox.Text = string.Join(", ", existing);
                }
                UpdateAudiencePreview();
            }
        };

        targetKeysBox.TextChanged += (_, _) => UpdateAudiencePreview();

        targetTypeCombo.SelectionChanged += (_, _) =>
        {
            var selected = (targetTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string;
            var isAllUsers = string.Equals(selected, nameof(NotificationTargetType.AllUsers), StringComparison.Ordinal);
            targetKeysBox.IsEnabled = !isAllUsers;
            if (isAllUsers)
            {
                targetKeysBox.Text = string.Empty;
                targetKeysBox.PlaceholderText = "Not required when All Users is selected";
            }
            else
            {
                targetKeysBox.PlaceholderText = selected switch
                {
                    nameof(NotificationTargetType.User) => "e.g. username or SID",
                    nameof(NotificationTargetType.Device) => "e.g. device UUID(s)",
                    nameof(NotificationTargetType.Site) => "e.g. site-a, site-b",
                    _ => "Comma-separated keys"
                };
            }

            RefreshTargetPicker(selected);
            UpdateAudiencePreview();
        };

        var hasDueCheck = new CheckBox { Content = "Set due date (hours from now)" };
        var dueHoursBox = new NumberBox
        {
            Minimum = 1,
            Maximum = 720,
            Value = 24,
            IsEnabled = false,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline
        };
        AutomationProperties.SetName(dueHoursBox, "Due In Hours");
        hasDueCheck.Checked += (_, _) => dueHoursBox.IsEnabled = true;
        hasDueCheck.Unchecked += (_, _) => dueHoursBox.IsEnabled = false;

        var errorText = CreateErrorTextBlock();

        var panel = new StackPanel { Spacing = 10, MinWidth = 440 };
        panel.Children.Add(titleBox);
        panel.Children.Add(summaryBox);
        panel.Children.Add(typeCombo);
        panel.Children.Add(priorityCombo);
        panel.Children.Add(targetTypeCombo);
        panel.Children.Add(pickerRow);
        panel.Children.Add(targetKeysBox);
        panel.Children.Add(audiencePreviewText);
        panel.Children.Add(hasDueCheck);
        panel.Children.Add(dueHoursBox);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = "Compose Notification",
            Content = panel,
            PrimaryButtonText = "Publish",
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
                var type = (typeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? nameof(NotificationType.Announcement);
                var priority = (priorityCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? nameof(NotificationPriority.Normal);
                var targetType = (targetTypeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? nameof(NotificationTargetType.AllUsers);

                DateTimeOffset? dueAtUtc = null;
                if (hasDueCheck.IsChecked == true && !double.IsNaN(dueHoursBox.Value))
                {
                    dueAtUtc = DateTimeOffset.UtcNow.AddHours(Math.Clamp(dueHoursBox.Value, 1, 720));
                }

                var error = await ViewModel.PublishNotificationAsync(
                    titleBox.Text,
                    summaryBox.Text,
                    type,
                    priority,
                    targetType,
                    targetKeysBox.Text,
                    dueAtUtc);

                if (error is not null)
                {
                    errorText.Text = error;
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

    private async void CancelNotificationButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null || (sender as FrameworkElement)?.Tag is not AdminNotificationSummaryItemViewModel item)
        {
            return;
        }

        var reasonBox = new TextBox
        {
            Header = "Cancellation Reason",
            PlaceholderText = "e.g. Superseded by updated advisory",
            Text = "Cancelled by supervisor/admin"
        };
        AutomationProperties.SetName(reasonBox, "Cancellation Reason");

        var errorText = CreateErrorTextBlock();

        var panel = new StackPanel { Spacing = 10, MinWidth = 360 };
        panel.Children.Add(new TextBlock
        {
            Text = $"Cancel notification \"{item.Title}\" for all recipients?",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(reasonBox);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = "Cancel Notification",
            Content = panel,
            PrimaryButtonText = "Cancel Notification",
            CloseButtonText = "Keep Active",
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
                var error = await ViewModel.CancelPublishedNotificationAsync(item, reasonBox.Text);
                if (error is not null)
                {
                    errorText.Text = error;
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

    private static TextBlock CreateErrorTextBlock()
    {
        var errorText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };

        if (Application.Current.Resources.TryGetValue("SystemFillColorCriticalBrush", out var brushObj) &&
            brushObj is Brush criticalBrush)
        {
            errorText.Foreground = criticalBrush;
        }

        return errorText;
    }
}
