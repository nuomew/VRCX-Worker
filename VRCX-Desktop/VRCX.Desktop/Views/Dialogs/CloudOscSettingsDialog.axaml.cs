using System;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using VRCX.Desktop.Services;
using VRCX.Desktop.ViewModels;
using VRCX.Desktop.Views.Controls;

namespace VRCX.Desktop.Views.Dialogs;

public sealed partial class CloudOscSettingsDialog : Window
{
    private readonly MainViewModel? _vm;
    private bool _syncingUi;

    public CloudOscSettingsDialog() => InitializeComponent();

    public CloudOscSettingsDialog(MainViewModel main)
    {
        InitializeComponent();
        _vm = main;
        DataContext = main;
        DialogWindowHelper.ConfigureModalWindow(this, main);

        SyncSendPortBoxFromVm();
        SyncListenPortBoxFromVm();
        SyncDeviceSelectionFromVm();
        UpdatePortConflictBanner();

        main.PropertyChanged += OnVmPropertyChanged;
        main.ChatAgentDevices.CollectionChanged += OnDevicesCollectionChanged;
        Closed += (_, _) =>
        {
            // Unsubscribe BEFORE committing ports so final commits never re-enter a closing dialog UI.
            main.PropertyChanged -= OnVmPropertyChanged;
            main.ChatAgentDevices.CollectionChanged -= OnDevicesCollectionChanged;
            CommitPortInputs(updateUi: false);
        };
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm == null) return;
        if (e.PropertyName == nameof(MainViewModel.OscSendPort))
        {
            SyncSendPortBoxFromVm();
        }
        else if (e.PropertyName == nameof(MainViewModel.OscListenPort))
        {
            SyncListenPortBoxFromVm();
        }
        if (e.PropertyName == nameof(MainViewModel.OscTargetDeviceId))
        {
            SyncDeviceSelectionFromVm();
        }
        if (e.PropertyName is nameof(MainViewModel.OscSendPort)
            or nameof(MainViewModel.OscListenPort)
            or nameof(MainViewModel.OscListenEnabled)
            or nameof(MainViewModel.OscForwardToVrchat)
            or nameof(MainViewModel.HasOscPortConflict))
        {
            UpdatePortConflictBanner();
        }
    }

    private void OnDevicesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        SyncDeviceSelectionFromVm();

    private void SyncSendPortBoxFromVm()
    {
        if (_vm == null) return;
        _syncingUi = true;
        try { SendPortBox.Text = _vm.OscSendPort.ToString(); }
        finally { _syncingUi = false; }
    }

    private void SyncListenPortBoxFromVm()
    {
        if (_vm == null) return;
        _syncingUi = true;
        try { ListenPortBox.Text = _vm.OscListenPort.ToString(); }
        finally { _syncingUi = false; }
    }

    private void SyncDeviceSelectionFromVm()
    {
        if (_vm == null) return;
        _syncingUi = true;
        try
        {
            string targetId = _vm.OscTargetDeviceId ?? string.Empty;
            int autoIdx = -1;
            int idx = -1;
            for (int i = 0; i < _vm.ChatAgentDevices.Count; i++)
            {
                string devId = _vm.ChatAgentDevices[i].DeviceId ?? string.Empty;
                if (devId.Length == 0 && autoIdx < 0) autoIdx = i;
                if (string.Equals(devId, targetId, StringComparison.Ordinal))
                {
                    idx = i;
                    break;
                }
            }
            if (_vm.ChatAgentDevices.Count > 0)
            {
                DeviceComboBox.SelectedIndex = idx >= 0 ? idx : (autoIdx >= 0 ? autoIdx : 0);
            }
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void OnDeviceSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingUi || _vm == null) return;
        int idx = DeviceComboBox.SelectedIndex;
        if (idx >= 0 && idx < _vm.ChatAgentDevices.Count)
        {
            _vm.OscTargetDeviceId = _vm.ChatAgentDevices[idx].DeviceId ?? string.Empty;
        }
    }

    private void OnPortTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_syncingUi || _vm == null) return;
        UpdatePortConflictBanner();
    }

    private void OnPortBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitPortInputs(updateUi: true);
            e.Handled = true;
        }
    }

    private void OnSendPortCommit(object? sender, RoutedEventArgs e)
    {
        if (_syncingUi || _vm == null) return;
        int parsed = Batch1ImageProcessor.ParseOscPortString(SendPortBox.Text, _vm.OscSendPort);
        _vm.OscSendPort = parsed;
        SyncSendPortBoxFromVm();
        UpdatePortConflictBanner();
    }

    private void OnListenPortCommit(object? sender, RoutedEventArgs e)
    {
        if (_syncingUi || _vm == null) return;
        int parsed = Batch1ImageProcessor.ParseOscPortString(ListenPortBox.Text, _vm.OscListenPort);
        _vm.OscListenPort = parsed;
        SyncListenPortBoxFromVm();
        UpdatePortConflictBanner();
    }

    private void CommitPortInputs(bool updateUi)
    {
        if (_vm == null) return;
        int send = Batch1ImageProcessor.ParseOscPortString(SendPortBox.Text, _vm.OscSendPort);
        int listen = Batch1ImageProcessor.ParseOscPortString(ListenPortBox.Text, _vm.OscListenPort);
        if (_vm.OscSendPort != send) _vm.OscSendPort = send;
        if (_vm.OscListenPort != listen) _vm.OscListenPort = listen;
        if (updateUi)
        {
            SyncSendPortBoxFromVm();
            SyncListenPortBoxFromVm();
            UpdatePortConflictBanner();
        }
    }

    private void UpdatePortConflictBanner()
    {
        if (_vm == null) return;
        int send = Batch1ImageProcessor.ParseOscPortString(SendPortBox.Text, _vm.OscSendPort);
        int listen = Batch1ImageProcessor.ParseOscPortString(ListenPortBox.Text, _vm.OscListenPort);
        PortConflictBanner.IsVisible = Batch1ImageProcessor.HasOscPortConflict(
            _vm.OscListenEnabled,
            _vm.OscForwardToVrchat,
            listen,
            send);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
