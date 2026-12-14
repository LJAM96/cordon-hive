using Hive.App.Services;
using Hive.App.ViewModels;
using Hive.Contracts;
using Hive.Domain.Software;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Hive.App.Views;

/// <summary>
/// The administrator dialogs behind each tool's Manage menu in Software Centre (and Add Tool): publish a new version,
/// set the update policy, approve a pending version, withdraw the current one, or roll back to an archived one.
/// </summary>
public sealed class SoftwareAdminDialogs(XamlRoot xamlRoot, Guid? productId = null)
{
    private XamlRoot? XamlRoot { get; } = xamlRoot;

    /// <summary>The tool the dialog opens on.</summary>
    private Guid? PreselectedProductId { get; } = productId;

    public SoftwareViewModel ViewModel => App.SoftwareViewModel;

    /// <summary>Selects the preselected tool in a tool picker (else the first).</summary>
    private void SelectProduct(ComboBox productCombo)
    {
        var match = productCombo.Items.OfType<SoftwareProductItemViewModel>()
            .FirstOrDefault(p => p.ProductId == PreselectedProductId);
        if (match is not null)
        {
            productCombo.SelectedItem = match;
        }
        else
        {
            productCombo.SelectedIndex = 0;
        }
    }

    public async Task AddProductAsync()
    {
        if (XamlRoot is null)
        {
            return;
        }

        var nameBox = new TextBox
        {
            Header = "Product Name",
            PlaceholderText = "e.g. Autopsy Forensic Browser"
        };
        AutomationProperties.SetName(nameBox, "Product Name");

        var publisherBox = new TextBox
        {
            Header = "Publisher",
            PlaceholderText = "e.g. Basis Technology"
        };
        AutomationProperties.SetName(publisherBox, "Publisher");

        var schemeCombo = new ComboBox
        {
            Header = "Version Scheme",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        schemeCombo.Items.Add(new ComboBoxItem { Content = "SemVer", Tag = nameof(VersionScheme.SemVer) });
        schemeCombo.Items.Add(new ComboBoxItem { Content = "NumericSegments", Tag = nameof(VersionScheme.NumericSegments) });
        schemeCombo.Items.Add(new ComboBoxItem { Content = "Exact", Tag = nameof(VersionScheme.Exact) });
        schemeCombo.SelectedIndex = 0;
        AutomationProperties.SetName(schemeCombo, "Version Scheme");

        var patternBox = new TextBox
        {
            Header = "Match Pattern (Display Name substring)",
            PlaceholderText = "e.g. Autopsy"
        };
        AutomationProperties.SetName(patternBox, "Match Pattern");

        var processesBox = new TextBox
        {
            Header = "Protected Process Names (optional, comma-separated)",
            PlaceholderText = "e.g. autopsy64.exe, java.exe"
        };
        AutomationProperties.SetName(processesBox, "Protected Process Names");

        var policyChoice = CreateUpdatePolicyChoice(nameof(SoftwareUpdatePolicy.NotifyOnly));

        var errorText = CreateErrorTextBlock();

        var panel = new StackPanel { Spacing = 10, MinWidth = 380 };
        panel.Children.Add(nameBox);
        panel.Children.Add(publisherBox);
        panel.Children.Add(schemeCombo);
        panel.Children.Add(patternBox);
        panel.Children.Add(processesBox);
        panel.Children.Add(policyChoice);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = "Add Managed Software Product",
            Content = panel,
            PrimaryButtonText = "Add Product",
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
                var scheme = (schemeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? nameof(VersionScheme.SemVer);
                var error = await ViewModel.AddProductAsync(
                    nameBox.Text,
                    publisherBox.Text,
                    scheme,
                    patternBox.Text,
                    processesBox.Text,
                    SelectedUpdatePolicy(policyChoice));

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

    /// <summary>
    /// One dialog for the whole "new version" flow: pick the tool and the installer (a folder, e.g. on the network
    /// share, or a single file); version, installer type and silent switches are detected; choose what must be
    /// closed first and whether PCs are notified or updated automatically; then copy, sign and release.
    /// </summary>
    private string PublishTitle => ViewModel.CanPublishWithoutApproval ? "Publish Update" : "Put Forward an Update";

    public async Task PublishUpdateAsync()
    {
        if (XamlRoot is null)
        {
            return;
        }

        if (ViewModel.Products.Count == 0)
        {
            await ShowSimpleNoticeAsync(PublishTitle, "Add the tool as a software product first (Add Product).");
            return;
        }

        InstallerSelection? selection = null;
        using var cancellation = new CancellationTokenSource();
        var publishing = false;

        var productCombo = new ComboBox
        {
            Header = "Tool",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            DisplayMemberPath = nameof(SoftwareProductItemViewModel.Name)
        };
        foreach (var product in ViewModel.Products.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            productCombo.Items.Add(product);
        }
        AutomationProperties.SetName(productCombo, "Tool");

        var pathBox = new TextBox
        {
            Header = "New version's installer (folder or file)",
            PlaceholderText = @"\\server\share\Tool\10.12",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(pathBox, "Installer Location");
        var browseFolder = new Button { Content = "Folder…" };
        var browseFile = new Button { Content = "File…" };
        var pathRow = new Grid { ColumnSpacing = 8 };
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pathRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        browseFolder.VerticalAlignment = VerticalAlignment.Bottom;
        browseFile.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetColumn(browseFolder, 1);
        Grid.SetColumn(browseFile, 2);
        pathRow.Children.Add(pathBox);
        pathRow.Children.Add(browseFolder);
        pathRow.Children.Add(browseFile);

        var detectedText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["HiveTextSecondaryBrush"],
            Text = "Hive copies the files to the server, so lab PCs don't need access to the share."
        };

        var versionBox = new TextBox { Header = "Version", PlaceholderText = "e.g. 10.12.0.1016" };
        AutomationProperties.SetName(versionBox, "Version");
        var familyCombo = new ComboBox { Header = "Installer type", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var family in SoftwareInstallerFamilies.All)
        {
            familyCombo.Items.Add(new ComboBoxItem { Content = InstallerInspector.FamilyLabel(family), Tag = family });
        }
        familyCombo.SelectedIndex = 0;
        AutomationProperties.SetName(familyCombo, "Installer Type");
        var argsBox = new TextBox
        {
            Header = "Silent install switches",
            Text = SoftwareInstallerFamilies.DefaultSilentArgs(SoftwareInstallerFamilies.Msi)
        };
        AutomationProperties.SetName(argsBox, "Silent Install Switches");

        var closeBox = new TextBox
        {
            Header = "Wait while these programs are open (comma separated)",
            PlaceholderText = "e.g. CellebritePhysicalAnalyzer.exe, Cellebrite.Main.Loader.exe"
        };
        AutomationProperties.SetName(closeBox, "Programs That Must Be Closed");

        // Portable tools (e.g. X-Ways): the folder is copied to each PC with a shortcut, no installer runs.
        var installDirBox = new TextBox { Header = "Install folder on each PC", PlaceholderText = @"C:\Program Files\X-Ways Forensics" };
        AutomationProperties.SetName(installDirBox, "Install Folder");
        var launchCombo = new ComboBox { Header = "Program the shortcut starts", HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(launchCombo, "Program To Start");
        var shortcutBox = new TextBox { Header = "Shortcut name (Start menu and desktop)" };
        AutomationProperties.SetName(shortcutBox, "Shortcut Name");
        var excludeBox = new TextBox
        {
            Header = "Leave out of the package (folders, file names, *.ext)",
            Text = InstallerInspector.DefaultPortableExclusions
        };
        AutomationProperties.SetName(excludeBox, "Leave Out Of Package");
        var portableHint = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["HiveTextSecondaryBrush"],
            Text = "Updates only replace the program's own files, while the tool is closed (replaced files are kept in a .previous folder). " +
                   "Cases, hash databases and settings already on a PC are never touched. Copies users keep elsewhere (Desktop, C:\\Tools…) are still detected."
        };
        var portablePanel = new StackPanel { Spacing = 12, Visibility = Visibility.Collapsed };
        portablePanel.Children.Add(installDirBox);
        portablePanel.Children.Add(launchCombo);
        portablePanel.Children.Add(shortcutBox);
        portablePanel.Children.Add(excludeBox);
        portablePanel.Children.Add(portableHint);

        void ShowFamilyFields(string family)
        {
            var portable = family == SoftwareInstallerFamilies.Portable;
            portablePanel.Visibility = portable ? Visibility.Visible : Visibility.Collapsed;
            argsBox.Visibility = portable ? Visibility.Collapsed : Visibility.Visible;
        }

        excludeBox.LostFocus += (_, _) =>
        {
            if (selection is { PortableFolder: { } folder })
            {
                var (found, error) = InstallerInspector.InspectPortable(folder, excludeBox.Text);
                detectedText.Text = found?.Summary ?? error ?? string.Empty;
                if (found is not null)
                {
                    selection = found with { MainFile = selection.MainFile };
                }
            }
        };

        void ApplyPortableDefaults(InstallerSelection found)
        {
            launchCombo.Items.Clear();
            foreach (var program in found.LaunchCandidates ?? Array.Empty<string>())
            {
                launchCombo.Items.Add(program);
            }
            launchCombo.SelectedIndex = launchCombo.Items.Count > 0 ? 0 : -1;
            var toolName = (productCombo.SelectedItem as SoftwareProductItemViewModel)?.Name ?? Path.GetFileName(found.PortableFolder!.TrimEnd('\\'));
            if (string.IsNullOrWhiteSpace(installDirBox.Text))
            {
                installDirBox.Text = $@"C:\Program Files\{toolName}";
            }
            if (string.IsNullOrWhiteSpace(shortcutBox.Text))
            {
                shortcutBox.Text = toolName;
            }
            if (string.IsNullOrWhiteSpace(closeBox.Text))
            {
                closeBox.Text = string.Join(", ", found.LaunchCandidates ?? Array.Empty<string>());
            }
        }

        launchCombo.SelectionChanged += (_, _) =>
        {
            if (selection is { PortableFolder: { } folder } current && launchCombo.SelectedItem is string program)
            {
                var path = Path.Combine(folder, program);
                selection = current with { MainFile = path };
                versionBox.Text = InstallerInspector.DetectFileVersion(path);
            }
        };

        familyCombo.SelectionChanged += (_, _) =>
        {
            if (familyCombo.SelectedItem is not ComboBoxItem { Tag: string family })
            {
                return;
            }

            argsBox.Text = SoftwareInstallerFamilies.DefaultSilentArgs(family);
            ShowFamilyFields(family);
            if (family == SoftwareInstallerFamilies.Portable && selection is not { IsPortable: true } && !string.IsNullOrWhiteSpace(pathBox.Text))
            {
                var (found, error) = InstallerInspector.InspectPortable(pathBox.Text);
                selection = found;
                detectedText.Text = found?.Summary ?? error ?? string.Empty;
                if (found is not null)
                {
                    versionBox.Text = found.Version;
                    ApplyPortableDefaults(found);
                }
            }
        };
        var detailsRow = new Grid { ColumnSpacing = 8 };
        detailsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        detailsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(familyCombo, 1);
        detailsRow.Children.Add(versionBox);
        detailsRow.Children.Add(familyCombo);

        var closeHint = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["HiveTextSecondaryBrush"]
        };

        var policyChoice = CreateUpdatePolicyChoice(nameof(SoftwareUpdatePolicy.NotifyOnly));
        var progressText = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var progressBar = new ProgressBar { Maximum = 1, Visibility = Visibility.Collapsed };
        var errorText = CreateErrorTextBlock();

        void ApplySelection(string path)
        {
            errorText.Visibility = Visibility.Collapsed;
            var (found, error) = InstallerInspector.Inspect(path);
            selection = found;
            if (found is null)
            {
                detectedText.Text = error ?? "That isn't an installer.";
                return;
            }

            detectedText.Text = found.Summary;
            versionBox.Text = found.Version;
            if (found.IsPortable)
            {
                ApplyPortableDefaults(found);
            }
            foreach (var item in familyCombo.Items.OfType<ComboBoxItem>())
            {
                if (Equals(item.Tag, found.Family))
                {
                    familyCombo.SelectedItem = item;
                }
            }
            argsBox.Text = SoftwareInstallerFamilies.DefaultSilentArgs(found.Family);
        }

        pathBox.LostFocus += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(pathBox.Text) && selection?.MainFile != pathBox.Text.Trim())
            {
                ApplySelection(pathBox.Text);
            }
        };
        browseFolder.Click += async (_, _) =>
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
                ApplySelection(folder.Path);
            }
        };
        browseFile.Click += async (_, _) =>
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".exe");
            picker.FileTypeFilter.Add(".msi");
            if (App.MainWindowInstance is { } window)
            {
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(window));
            }
            if (await picker.PickSingleFileAsync() is { } file)
            {
                pathBox.Text = file.Path;
                ApplySelection(file.Path);
            }
        };

        productCombo.SelectionChanged += async (_, _) =>
        {
            if (productCombo.SelectedItem is not SoftwareProductItemViewModel selected)
            {
                return;
            }

            closeHint.Text = selected.Dto.ProtectedProcessNames.Count > 0
                ? $"Always waited for: {string.Join(", ", selected.Dto.ProtectedProcessNames)}."
                : "Forced updates install silently in the background, but never while one of these programs is open.";
            var current = await ViewModel.GetUpdatePolicyAsync(selected.ProductId);
            if (ReferenceEquals(productCombo.SelectedItem, selected))
            {
                policyChoice.SelectedIndex = current == nameof(SoftwareUpdatePolicy.ForceUpdate) ? 1 : 0;
            }
        };

        var panel = new StackPanel { Spacing = 12, MinWidth = 480, MaxWidth = 560 };
        panel.Children.Add(productCombo);
        panel.Children.Add(pathRow);
        panel.Children.Add(detectedText);
        panel.Children.Add(detailsRow);
        panel.Children.Add(argsBox);
        panel.Children.Add(portablePanel);
        panel.Children.Add(closeBox);
        panel.Children.Add(closeHint);
        // The update policy changes every PC straight away, so only the catalogue's admins set it.
        if (ViewModel.CanManageCatalogue)
        {
            panel.Children.Add(policyChoice);
        }
        panel.Children.Add(progressText);
        panel.Children.Add(progressBar);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = PublishTitle,
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = ViewModel.CanPublishWithoutApproval ? "Publish" : "Submit for Approval",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        dialog.Closing += (_, args) =>
        {
            if (publishing && args.Result == ContentDialogResult.None)
            {
                cancellation.Cancel();
            }
        };

        dialog.PrimaryButtonClick += async (s, args) =>
        {
            var deferral = args.GetDeferral();
            s.IsPrimaryButtonEnabled = false;
            try
            {
                errorText.Visibility = Visibility.Collapsed;
                string? error = null;
                if (productCombo.SelectedItem is not SoftwareProductItemViewModel product)
                {
                    error = "Choose the tool this update is for.";
                }
                else if (selection is null)
                {
                    error = "Choose the folder or file with the new installer.";
                }
                else if (string.IsNullOrWhiteSpace(versionBox.Text))
                {
                    error = "Enter the new version number.";
                }
                else if (familyCombo.SelectedItem is not ComboBoxItem { Tag: string family })
                {
                    error = "Choose the installer type.";
                }
                else if (family == SoftwareInstallerFamilies.Portable && selection is not { IsPortable: true })
                {
                    error = "A portable tool must be a folder: pick the tool's folder.";
                }
                else if (family == SoftwareInstallerFamilies.Portable &&
                         PortableInstallSpec.Validate(installDirBox.Text, launchCombo.SelectedItem as string, shortcutBox.Text) is { } portableError)
                {
                    error = portableError;
                }
                else if (family != SoftwareInstallerFamilies.Portable && selection.IsPortable)
                {
                    error = "That folder has no single installer. Choose \"Portable folder\" as the installer type, or pick the installer file.";
                }
                else if (family != SoftwareInstallerFamilies.Portable && !SoftwareInstallerFamilies.AreSafeArguments(argsBox.Text))
                {
                    error = "Silent switches may only use letters, digits and / - _ = . : + , (no paths or quotes).";
                }
                else
                {
                    publishing = true;
                    progressText.Visibility = Visibility.Visible;
                    progressBar.Visibility = Visibility.Visible;
                    foreach (var control in new Control[] { productCombo, pathBox, browseFolder, browseFile, versionBox, familyCombo, argsBox, closeBox, installDirBox, launchCombo, shortcutBox, excludeBox })
                    {
                        control.IsEnabled = false;
                    }
                    policyChoice.IsEnabled = false;

                    var programs = closeBox.Text
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .ToArray();
                    try
                    {
                        error = await ViewModel.PublishUpdateAsync(
                            product.ProductId,
                            selection,
                            versionBox.Text,
                            family,
                            argsBox.Text,
                            programs,
                            ViewModel.CanManageCatalogue ? SelectedUpdatePolicy(policyChoice) : string.Empty,
                            new Progress<string>(text => progressText.Text = text),
                            new Progress<double>(value => progressBar.Value = value),
                            cancellation.Token,
                            family == SoftwareInstallerFamilies.Portable
                                ? new PortableInstallRequest(installDirBox.Text.Trim(), (string)launchCombo.SelectedItem!, shortcutBox.Text.Trim())
                                : null,
                            excludeBox.Text);
                    }
                    catch (OperationCanceledException)
                    {
                        error = "Cancelled.";
                    }
                    finally
                    {
                        publishing = false;
                    }

                    if (error is not null)
                    {
                        foreach (var control in new Control[] { productCombo, pathBox, browseFolder, browseFile, versionBox, familyCombo, argsBox, closeBox, installDirBox, launchCombo, shortcutBox, excludeBox })
                        {
                            control.IsEnabled = true;
                        }
                        policyChoice.IsEnabled = true;
                        progressBar.Visibility = Visibility.Collapsed;
                    }
                }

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

        SelectProduct(productCombo);
        await dialog.ShowAsync();
    }

    public async Task UpdatePolicyAsync()
    {
        if (XamlRoot is null)
        {
            return;
        }

        if (ViewModel.Products.Count == 0)
        {
            await new ContentDialog
            {
                Title = "Update Policy",
                Content = "Add a software product first.",
                CloseButtonText = "OK",
                XamlRoot = XamlRoot
            }.ShowAsync();
            return;
        }

        var productCombo = new ComboBox
        {
            Header = "Tool",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            DisplayMemberPath = nameof(SoftwareProductItemViewModel.Name)
        };
        foreach (var product in ViewModel.Products.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            productCombo.Items.Add(product);
        }
        AutomationProperties.SetName(productCombo, "Tool");

        var policyChoice = CreateUpdatePolicyChoice(nameof(SoftwareUpdatePolicy.NotifyOnly));
        policyChoice.IsEnabled = false;
        var errorText = CreateErrorTextBlock();

        productCombo.SelectionChanged += async (_, _) =>
        {
            if (productCombo.SelectedItem is not SoftwareProductItemViewModel selected)
            {
                return;
            }

            policyChoice.IsEnabled = false;
            var current = await ViewModel.GetUpdatePolicyAsync(selected.ProductId);
            if (ReferenceEquals(productCombo.SelectedItem, selected))
            {
                policyChoice.SelectedIndex = current == nameof(SoftwareUpdatePolicy.ForceUpdate) ? 1 : 0;
                policyChoice.IsEnabled = true;
            }
        };

        var panel = new StackPanel { Spacing = 12, MinWidth = 420, MaxWidth = 480 };
        panel.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = "Applies when a newer release of the tool is approved and signed, to lab PCs running an older version."
        });
        panel.Children.Add(productCombo);
        panel.Children.Add(policyChoice);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = "Software Update Policy",
            Content = panel,
            PrimaryButtonText = "Save",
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
                string? error;
                if (productCombo.SelectedItem is not SoftwareProductItemViewModel selected)
                {
                    error = "Choose a tool.";
                }
                else
                {
                    error = await ViewModel.SetUpdatePolicyAsync(selected.ProductId, SelectedUpdatePolicy(policyChoice));
                }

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

        SelectProduct(productCombo);
        await dialog.ShowAsync();
    }

    /// <summary>"Notify only" / "Force update" choice with a one-line explanation of each.</summary>
    private static RadioButtons CreateUpdatePolicyChoice(string current)
    {
        var choice = new RadioButtons { Header = "When a new version is approved" };
        choice.Items.Add(PolicyOption(
            nameof(SoftwareUpdatePolicy.NotifyOnly),
            "Notify only",
            "Users of PCs with an older version get a notification to update from Software Centre."));
        choice.Items.Add(PolicyOption(
            nameof(SoftwareUpdatePolicy.ForceUpdate),
            "Force update",
            "The agent installs it quietly on every PC with an older version, once the tool is closed. No restarts."));
        choice.SelectedIndex = current == nameof(SoftwareUpdatePolicy.ForceUpdate) ? 1 : 0;
        AutomationProperties.SetName(choice, "Update Policy");
        return choice;
    }

    private static RadioButton PolicyOption(string tag, string title, string description)
    {
        var content = new StackPanel { Spacing = 2 };
        content.Children.Add(new TextBlock { Text = title });
        content.Children.Add(new TextBlock
        {
            Text = description,
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["HiveTextSecondaryBrush"]
        });
        var option = new RadioButton { Content = content, Tag = tag };
        AutomationProperties.SetName(option, title);
        return option;
    }

    private static string SelectedUpdatePolicy(RadioButtons choice) =>
        (choice.SelectedItem as RadioButton)?.Tag as string ?? nameof(SoftwareUpdatePolicy.NotifyOnly);

    public async Task ApproveSelectedReleaseAsync()
    {
        if (ViewModel.SelectedRelease is not { } release)
        {
            return;
        }

        var reason = await PromptForReasonAsync(
            $"Approve {release.ProductName} {release.VersionRaw}",
            $"Approval requires a rationale (created by {release.Dto.CreatedBySid}).",
            "Approval Rationale",
            "Approve Release");
        if (reason is not null)
        {
            await ViewModel.ApproveSelectedReleaseWithReasonAsync(reason);
        }
    }

    public async Task WithdrawSelectedReleaseAsync()
    {
        if (ViewModel.SelectedRelease is not { } release)
        {
            return;
        }

        var reason = await PromptForReasonAsync(
            $"Withdraw {release.ProductName} {release.VersionRaw}",
            "Withdrawn releases can no longer be approved or deployed to workstations.",
            "Withdrawal Reason",
            "Withdraw Release");
        if (reason is not null)
        {
            await ViewModel.WithdrawSelectedReleaseWithReasonAsync(reason);
        }
    }

    public async Task RollBackToSelectedReleaseAsync()
    {
        if (ViewModel.SelectedRelease is not { } release)
        {
            return;
        }

        var reason = await PromptForReasonAsync(
            $"Roll {release.ProductName} back to {release.VersionRaw}",
            $"The current version is withdrawn (kept in the archive). Every lab PC that has it uninstalls it and reinstalls {release.VersionRaw} once {release.ProductName} is closed.",
            "What is wrong with the current version?",
            "Roll Back");
        if (reason is not null)
        {
            await ViewModel.RollBackToSelectedReleaseAsync(reason);
        }
    }

    private async Task<string?> PromptForReasonAsync(
        string title,
        string subtitle,
        string header,
        string primaryButtonText)
    {
        if (XamlRoot is null)
        {
            return null;
        }

        var reasonBox = new TextBox
        {
            Header = header,
            PlaceholderText = "Enter mandatory rationale...",
            AcceptsReturn = false
        };
        AutomationProperties.SetName(reasonBox, header);
        var errorText = CreateErrorTextBlock();

        var panel = new StackPanel { Spacing = 8, MinWidth = 360 };
        panel.Children.Add(new TextBlock { Text = subtitle, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(reasonBox);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = title,
            Content = panel,
            PrimaryButtonText = primaryButtonText,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        string? resultReason = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (string.IsNullOrWhiteSpace(reasonBox.Text))
            {
                errorText.Text = "A reason is required.";
                errorText.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }

            resultReason = reasonBox.Text.Trim();
        };

        var choice = await dialog.ShowAsync();
        return choice == ContentDialogResult.Primary ? resultReason : null;
    }

    private async Task ShowSimpleNoticeAsync(string title, string message)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "OK",
            XamlRoot = XamlRoot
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
