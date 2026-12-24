using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Aegis.Samples.Contracts;

namespace Aegis.Samples.Wpf;

public partial class MainWindow : Window
{
    private readonly HttpClient _client = new() { BaseAddress = new Uri("http://127.0.0.1:5180/") };
    private readonly SampleApi _api;

    public MainWindow()
    {
        InitializeComponent();
        _api = new SampleApi(_client);
    }

    protected override void OnClosed(EventArgs e)
    {
        _client.Dispose();
        base.OnClosed(e);
    }

    private async void Refresh(object sender, RoutedEventArgs e)
    {
        Toggle(false);
        try
        {
            var selected = (Role.SelectedItem as RoleRoutes)?.Role;
            var roles = await _api.RolesAsync();
            Role.ItemsSource = roles;
            Role.SelectedItem = roles.FirstOrDefault(item => item.Role == selected) ?? roles.FirstOrDefault();
            History.ItemsSource = await _api.HistoryAsync();
            ShowDevices(await _api.LocalModelsAsync());
            Status.Text = string.Empty;
        }
        catch (HttpRequestException)
        {
            Status.Text = "Cannot read the sample API. Check that the ASP.NET sample is running.";
        }
        catch (OperationCanceledException)
        {
            Status.Text = "The API request was cancelled or timed out.";
        }
        finally
        {
            Toggle(true);
        }
    }

    private async void Send(object sender, RoutedEventArgs e)
    {
        if (Role.SelectedItem is not RoleRoutes role || Classification.SelectedItem is not ComboBoxItem classification ||
            string.IsNullOrWhiteSpace(Prompt.Text))
        {
            Status.Text = "Choose a role and enter a prompt.";
            return;
        }

        Toggle(false);
        try
        {
            var reply = await _api.SendAsync(new PromptRequest(role.Role, Prompt.Text, (string)classification.Content,
                (PreferredDevice.SelectedItem as ComboBoxItem)?.Tag as string));
            Prompt.Clear();
            var device = reply.Device is null ? "" : $" [{reply.Device.ToUpperInvariant()} {reply.ExecutionProvider}]";
            Status.Text = $"{reply.Provider} / {reply.Model}{device}: {reply.Text}"
                + (reply.HistoryRecorded ? string.Empty : " (History was not recorded.)");
            History.ItemsSource = await _api.HistoryAsync();
        }
        catch (HttpRequestException)
        {
            Status.Text = "The API could not confirm a reply or refresh history. Refresh before sending again.";
        }
        catch (OperationCanceledException)
        {
            Status.Text = "The API did not confirm a reply. Refresh before sending again.";
        }
        finally
        {
            Toggle(true);
        }
    }

    private async void CheckDevices(object sender, RoutedEventArgs e)
    {
        Toggle(false);
        try
        {
            ShowDevices(await _api.CheckDevicesAsync());
            Status.Text = "Local device checks finished.";
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
        {
            Status.Text = "The API did not complete the local device checks.";
        }
        finally
        {
            Toggle(true);
        }
    }

    private void ShowDevices(LocalModelCapabilities[] models)
    {
        DeviceMatrix.ItemsSource = models;
        Devices.Visibility = models.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Toggle(bool enabled)
    {
        SendButton.IsEnabled = enabled && Role.SelectedItem is not null;
        RefreshButton.IsEnabled = enabled;
        Prompt.IsEnabled = enabled;
        Role.IsEnabled = enabled;
        Classification.IsEnabled = enabled;
        PreferredDevice.IsEnabled = enabled;
        CheckDevicesButton.IsEnabled = enabled;
    }
}
