using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PhantomDM.App.Services;

namespace PhantomDM.App.ViewModels;

public sealed class HashViewModel : ObservableObject
{
    private readonly AppServices _services;
    private CancellationTokenSource? _cts;
    private string _filePath = string.Empty;
    private string _expectedHash = string.Empty;
    private string _computedHash = string.Empty;
    private string _resultText = string.Empty;
    private double _progress;
    private bool _isComputing;
    private int _algorithmIndex;

    public HashViewModel(AppServices services, string? initialFile = null)
    {
        _services = services;
        _filePath = initialFile ?? string.Empty;
        BrowseCommand = new RelayCommand(Browse);
        ComputeCommand = new AsyncRelayCommand(ComputeAsync, () => !IsComputing);
        CancelCommand = new RelayCommand(() => _cts?.Cancel());
    }

    public string[] Algorithms => ["SHA-256", "SHA-1", "MD5"];

    public int AlgorithmIndex
    {
        get => _algorithmIndex;
        set => SetProperty(ref _algorithmIndex, value);
    }

    public string FilePath
    {
        get => _filePath;
        set => SetProperty(ref _filePath, value);
    }

    public string ExpectedHash
    {
        get => _expectedHash;
        set => SetProperty(ref _expectedHash, value);
    }

    public string ComputedHash
    {
        get => _computedHash;
        private set => SetProperty(ref _computedHash, value);
    }

    public string ResultText
    {
        get => _resultText;
        private set => SetProperty(ref _resultText, value);
    }

    public double Progress
    {
        get => _progress;
        private set => SetProperty(ref _progress, value);
    }

    public bool IsComputing
    {
        get => _isComputing;
        private set { if (SetProperty(ref _isComputing, value)) ComputeCommand.RaiseCanExecuteChanged(); }
    }

    public RelayCommand BrowseCommand { get; }
    public AsyncRelayCommand ComputeCommand { get; }
    public RelayCommand CancelCommand { get; }

    private void Browse()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "All files (*.*)|*.*" };
        if (dialog.ShowDialog() == true)
            FilePath = dialog.FileName;
    }

    private async Task ComputeAsync()
    {
        if (!File.Exists(FilePath))
        {
            ResultText = _services.Localization.Get("Str_FileNotFound");
            return;
        }
        _cts = new CancellationTokenSource();
        IsComputing = true;
        ResultText = string.Empty;
        ComputedHash = string.Empty;
        Progress = 0;
        try
        {
            var algorithm = AlgorithmIndex switch
            {
                1 => HashAlgorithmKind.Sha1,
                2 => HashAlgorithmKind.Md5,
                _ => HashAlgorithmKind.Sha256,
            };
            var progress = new Progress<double>(p => Progress = p);
            ComputedHash = await HashService.ComputeAsync(FilePath, algorithm, progress, _cts.Token);
            if (!string.IsNullOrWhiteSpace(ExpectedHash))
            {
                var match = string.Equals(
                    ComputedHash, ExpectedHash.Trim(), StringComparison.OrdinalIgnoreCase);
                ResultText = _services.Localization.Get(match ? "Str_HashMatch" : "Str_HashMismatch");
            }
        }
        catch (OperationCanceledException)
        {
            ResultText = string.Empty;
        }
        catch (Exception ex)
        {
            _services.Log.Error("Hash computation failed.", ex);
            ResultText = _services.Localization.Get("Str_ErrorGeneric");
        }
        finally
        {
            IsComputing = false;
        }
    }
}
