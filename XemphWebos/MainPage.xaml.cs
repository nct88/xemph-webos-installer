using System.Text;
using XemphWebos.Services;

namespace XemphWebos;

public partial class MainPage : ContentPage
{
	private const string PrefTvIp = "webos_tv_ip";
	private const string PrefPassphrase = "webos_passphrase";

	private readonly WebosClient _client = new();
	private readonly StringBuilder _logBuilder = new();
	private WebosCatalogInfo? _catalog;
	private bool _busy;

	public MainPage()
	{
		InitializeComponent();
		AppVersionBadge.Text = $"v{AppInfo.Current.VersionString}";
		TvIpEntry.Text = Preferences.Get(PrefTvIp, string.Empty);
		PassphraseEntry.Text = Preferences.Get(PrefPassphrase, string.Empty);
	}

	protected override async void OnAppearing()
	{
		base.OnAppearing();
		if (_catalog is null)
			await RefreshCatalogAsync();
	}

	private async Task RefreshCatalogAsync()
	{
		try
		{
			_catalog = await _client.FetchCatalogAsync();
			PackageInfoLabel.Text = $"{_catalog.Name} · v{_catalog.Version} ({_catalog.Size / 1024.0:0.0} KB) · {_catalog.FileName}";
		}
		catch (Exception ex)
		{
			PackageInfoLabel.Text = $"Không kiểm tra được phiên bản mới: {ex.Message}";
		}
	}

	private void OnPassphraseTextChanged(object? sender, TextChangedEventArgs e)
	{
		if (sender is Entry entry && !string.IsNullOrEmpty(e.NewTextValue))
		{
			var upper = e.NewTextValue.Trim().ToUpperInvariant();
			if (upper != e.NewTextValue)
				entry.Text = upper;
		}
	}

	private void SetBusy(bool busy)
	{
		_busy = busy;
		MainThread.BeginInvokeOnMainThread(() =>
		{
			BusyIndicator.IsVisible = busy;
			BusyIndicator.IsRunning = busy;
			ScanButton.IsEnabled = !busy;
			TestButton.IsEnabled = !busy;
			ExtendButton.IsEnabled = !busy;
			InstallR2Button.IsEnabled = !busy;
			InstallFileButton.IsEnabled = !busy;
			LaunchTvButton.IsEnabled = !busy;
		});
	}

	private void AppendLog(string message)
	{
		var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
		lock (_logBuilder)
		{
			if (_logBuilder.Length > 0) _logBuilder.AppendLine();
			_logBuilder.Append(line);
		}
		MainThread.BeginInvokeOnMainThread(() =>
		{
			lock (_logBuilder)
			{
				LogLabel.Text = _logBuilder.ToString();
			}
		});
	}

	private void ClearLog()
	{
		lock (_logBuilder) _logBuilder.Clear();
	}

	private bool TryGetInputs(out string ip, out string passphrase)
	{
		ip = (TvIpEntry.Text ?? string.Empty).Trim();
		passphrase = (PassphraseEntry.Text ?? string.Empty).Trim().ToUpperInvariant();
		if (string.IsNullOrWhiteSpace(ip))
		{
			_ = DisplayAlert("Thiếu thông tin", "Vui lòng nhập Địa chỉ IP của TV LG (xem trong ứng dụng Developer Mode trên TV).", "Đóng");
			return false;
		}
		if (string.IsNullOrWhiteSpace(passphrase))
		{
			_ = DisplayAlert("Thiếu thông tin", "Vui lòng nhập mã Passphrase 6 ký tự hiển thị trong ứng dụng Developer Mode trên TV LG.", "Đóng");
			return false;
		}
		Preferences.Set(PrefTvIp, ip);
		Preferences.Set(PrefPassphrase, passphrase);
		return true;
	}

	private async void OnScanClicked(object? sender, EventArgs e)
	{
		if (_busy) return;
		SetBusy(true);
		ClearLog();
		AppendLog("Đang quét TV LG webOS trong mạng Wi-Fi...");
		try
		{
			var tvs = await _client.ScanLanTvsAsync(AppendLog);
			DiscoveredTvsLayout.Children.Clear();
			if (tvs.Count == 0)
			{
				DiscoveredTvsLayout.IsVisible = false;
				AppendLog("Không tự tìm thấy TV LG qua SSDP. Bạn có thể nhập tay Địa chỉ IP hiển thị trên TV.");
			}
			else
			{
				DiscoveredTvsLayout.IsVisible = true;
				AppendLog($"Tìm thấy {tvs.Count} TV LG trên mạng. Chạm vào TV để điền nhanh IP.");
				foreach (var tv in tvs)
				{
					var btn = new Button
					{
						Text = tv.Label,
						FontSize = 12,
						HeightRequest = 36,
						CornerRadius = 9,
						BackgroundColor = tv.KeyServerOpen ? Color.FromArgb("#14532D") : Color.FromArgb("#1E293B"),
						TextColor = Colors.White
					};
					btn.Clicked += (_, _) =>
					{
						TvIpEntry.Text = tv.Ip;
						Preferences.Set(PrefTvIp, tv.Ip);
						AppendLog($"Đã chọn TV IP: {tv.Ip}");
					};
					DiscoveredTvsLayout.Children.Add(btn);
				}
				if (string.IsNullOrWhiteSpace(TvIpEntry.Text))
					TvIpEntry.Text = tvs[0].Ip;
			}
		}
		catch (Exception ex)
		{
			AppendLog($"Lỗi quét mạng: {ex.Message}");
		}
		finally
		{
			SetBusy(false);
		}
	}

	private async void OnTestConnectionClicked(object? sender, EventArgs e)
	{
		if (_busy || !TryGetInputs(out var ip, out var passphrase)) return;
		SetBusy(true);
		ClearLog();
		try
		{
			var res = await _client.TestConnectionAsync(ip, passphrase, AppendLog);
			ConnectionStatusLabel.Text = res.Summary;
			ConnectionStatusLabel.TextColor = Color.FromArgb("#4ADE80");
		}
		catch (Exception ex)
		{
			ConnectionStatusLabel.Text = $"Lỗi kết nối: {ex.Message}";
			ConnectionStatusLabel.TextColor = Color.FromArgb("#F87171");
			AppendLog($"LỖI: {ex.Message}");
		}
		finally
		{
			SetBusy(false);
		}
	}

	private async void OnExtendDevModeClicked(object? sender, EventArgs e)
	{
		if (_busy || !TryGetInputs(out var ip, out var passphrase)) return;
		SetBusy(true);
		ClearLog();
		try
		{
			var remaining = await _client.ExtendDevModeSessionAsync(ip, passphrase, AppendLog);
			ConnectionStatusLabel.Text = $"Đã gia hạn Dev Mode · Còn lại: {remaining}";
			ConnectionStatusLabel.TextColor = Color.FromArgb("#4ADE80");
			await DisplayAlert("Thành công", $"Đã gia hạn phiên Developer Mode trên TV LG.\nThời gian còn lại: {remaining}", "Đóng");
		}
		catch (Exception ex)
		{
			AppendLog($"LỖI gia hạn: {ex.Message}");
			await DisplayAlert("Không gia hạn được", ex.Message, "Đóng");
		}
		finally
		{
			SetBusy(false);
		}
	}

	private async void OnInstallR2Clicked(object? sender, EventArgs e)
	{
		if (_busy || !TryGetInputs(out var ip, out var passphrase)) return;
		SetBusy(true);
		ClearLog();
		try
		{
			var catalog = _catalog ?? await _client.FetchCatalogAsync();
			_catalog = catalog;
			var ipkBytes = await _client.DownloadIpkFromR2Async(catalog, AppendLog);
			await _client.InstallIpkBytesAsync(ip, passphrase, ipkBytes, catalog.Id, AppendLog);
			ConnectionStatusLabel.Text = $"Đã cài xong {catalog.Name} v{catalog.Version} lên TV LG!";
			ConnectionStatusLabel.TextColor = Color.FromArgb("#4ADE80");
			await DisplayAlert("Cài đặt thành công", $"Đã cài {catalog.Name} v{catalog.Version} lên TV LG ({ip}). Nếu chưa thấy biểu tượng, hãy mở Home → Apps trên TV.", "Tuyệt vời");
		}
		catch (Exception ex)
		{
			ConnectionStatusLabel.Text = $"Cài đặt thất bại: {ex.Message}";
			ConnectionStatusLabel.TextColor = Color.FromArgb("#F87171");
			AppendLog($"LỖI: {ex.Message}");
			await DisplayAlert("Cài đặt thất bại", ex.Message, "Đóng");
		}
		finally
		{
			SetBusy(false);
		}
	}

	private async void OnInstallLocalIpkClicked(object? sender, EventArgs e)
	{
		if (_busy || !TryGetInputs(out var ip, out var passphrase)) return;
		try
		{
			var picked = await FilePicker.Default.PickAsync(new PickOptions
			{
				PickerTitle = "Chọn tệp .ipk cho TV LG webOS"
			});
			if (picked is null) return;

			SetBusy(true);
			ClearLog();
			AppendLog($"Đang đọc tệp {picked.FileName}...");
			await using var stream = await picked.OpenReadAsync();
			using var ms = new MemoryStream();
			await stream.CopyToAsync(ms);
			var bytes = ms.ToArray();

			await _client.InstallIpkBytesAsync(ip, passphrase, bytes, null, AppendLog);
			ConnectionStatusLabel.Text = $"Đã cài xong {picked.FileName} lên TV LG!";
			ConnectionStatusLabel.TextColor = Color.FromArgb("#4ADE80");
			await DisplayAlert("Cài đặt thành công", $"Đã cài {picked.FileName} lên TV LG ({ip}).", "Đóng");
		}
		catch (Exception ex)
		{
			AppendLog($"LỖI: {ex.Message}");
			await DisplayAlert("Cài đặt thất bại", ex.Message, "Đóng");
		}
		finally
		{
			SetBusy(false);
		}
	}

	private async void OnLaunchTvClicked(object? sender, EventArgs e)
	{
		if (_busy || !TryGetInputs(out var ip, out var passphrase)) return;
		SetBusy(true);
		ClearLog();
		try
		{
			await _client.LaunchAppAsync(ip, passphrase, WebosClient.DefaultAppId, AppendLog);
			ConnectionStatusLabel.Text = "Đã mở XemPhim trên TV LG.";
			ConnectionStatusLabel.TextColor = Color.FromArgb("#4ADE80");
		}
		catch (Exception ex)
		{
			AppendLog($"LỖI mở app: {ex.Message}");
			await DisplayAlert("Không mở được ứng dụng", ex.Message, "Đóng");
		}
		finally
		{
			SetBusy(false);
		}
	}
}
