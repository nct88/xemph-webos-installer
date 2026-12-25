using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Renci.SshNet;

namespace XemphWebos.Services;

public sealed record WebosCatalogInfo(
	string Id,
	string Name,
	string Version,
	string Description,
	string DownloadUrl,
	string FileName,
	long Size,
	string Sha256);

public sealed record DiscoveredTv(string Ip, string Label, bool KeyServerOpen);

public sealed record ConnectionCheckResult(
	bool Connected,
	string Summary,
	string? DevModeRemaining,
	string? SessionToken);

public sealed class WebosClient
{
	public const string CatalogUrl = "https://tv.xemph.im/packages/catalog.json";
	private const string FallbackIpkUrl = "https://tv.xemph.im/packages/xemph-tv-lg-webos-2.0.0.ipk";
	private const string FallbackSha256 = "55f241b9b13e3cc1bc4a9a872d9baa0ed6fb3fb6147b38610309f8f17aa41a76";
	public const string DefaultAppId = "im.xemph.tv";
	private const int KeyServerPort = 9991;
	private const int SshPort = 9922;
	private const string SshUser = "prisoner";
	private const string RemoteTempIpk = "/media/developer/temp/xemph_install.ipk";

	private static readonly HttpClient Http = new()
	{
		Timeout = TimeSpan.FromSeconds(20)
	};

	static WebosClient()
	{
		Http.DefaultRequestHeaders.UserAgent.ParseAdd("XemPhimWebOS/1.0");
	}

	public async Task<WebosCatalogInfo> FetchCatalogAsync(CancellationToken ct = default)
	{
		var fallback = new WebosCatalogInfo(
			Id: DefaultAppId,
			Name: "XemPhim (xemph.im)",
			Version: "2.0.0",
			Description: "Ứng dụng XemPhim chính thức cho Smart TV LG webOS.",
			DownloadUrl: FallbackIpkUrl,
			FileName: "xemph-tv-lg-webos-2.0.0.ipk",
			Size: 177156,
			Sha256: FallbackSha256);

		try
		{
			using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
			cts.CancelAfter(TimeSpan.FromSeconds(8));
			var json = await Http.GetStringAsync(CatalogUrl, cts.Token);
			using var doc = JsonDocument.Parse(json);
			if (!doc.RootElement.TryGetProperty("webos", out var w))
				return fallback;

			string GetStr(string prop, string def) =>
				w.TryGetProperty(prop, out var el) && el.GetString() is { Length: > 0 } s ? s : def;

			long size = fallback.Size;
			if (w.TryGetProperty("size", out var szEl) && szEl.TryGetInt64(out var parsed) && parsed > 0)
				size = parsed;

			return new WebosCatalogInfo(
				Id: GetStr("id", fallback.Id),
				Name: GetStr("name", fallback.Name),
				Version: GetStr("version", fallback.Version),
				Description: GetStr("description", fallback.Description),
				DownloadUrl: GetStr("downloadUrl", fallback.DownloadUrl),
				FileName: GetStr("fileName", fallback.FileName),
				Size: size,
				Sha256: GetStr("sha256", fallback.Sha256));
		}
		catch
		{
			return fallback;
		}
	}

	public async Task<IReadOnlyList<DiscoveredTv>> ScanLanTvsAsync(Action<string>? log = null, CancellationToken ct = default)
	{
		var ips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

		await Task.Run(async () =>
		{
			try
			{
				using var udp = new UdpClient();
				udp.Client.ReceiveTimeout = 600;
				udp.EnableBroadcast = true;

				var ep = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
				string[] targets =
				[
					"urn:lge-com:service:webos-second-screen:1",
					"ssdp:all"
				];
				foreach (var st in targets)
				{
					var msg =
						"M-SEARCH * HTTP/1.1\r\n" +
						"HOST: 239.255.255.250:1900\r\n" +
						"MAN: \"ssdp:discover\"\r\n" +
						"MX: 2\r\n" +
						$"ST: {st}\r\n\r\n";
					var bytes = Encoding.ASCII.GetBytes(msg);
					await udp.SendAsync(bytes, bytes.Length, ep);
				}

				var deadline = DateTime.UtcNow.AddSeconds(2.6);
				while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
				{
					try
					{
						using var rcts = CancellationTokenSource.CreateLinkedTokenSource(ct);
						rcts.CancelAfter(450);
						var res = await udp.ReceiveAsync(rcts.Token);
						var payload = Encoding.UTF8.GetString(res.Buffer);
						if (payload.Contains("lge", StringComparison.OrdinalIgnoreCase) ||
							payload.Contains("webOS", StringComparison.OrdinalIgnoreCase) ||
							payload.Contains("LG", StringComparison.Ordinal))
						{
							var ip = res.RemoteEndPoint.Address.ToString();
							ips.Add(ip);
							labels[ip] = "TV LG webOS";
						}
					}
					catch (OperationCanceledException)
					{
						// next poll until deadline
					}
					catch (SocketException)
					{
						// timeout
					}
				}
			}
			catch (Exception ex)
			{
				log?.Invoke($"Quét SSDP không khả dụng: {ex.Message}");
			}
		}, ct);

		var list = new List<DiscoveredTv>();
		foreach (var ip in ips.OrderBy(x => x))
		{
			var keyOpen = await ProbeTcpAsync(ip, KeyServerPort, 700, ct);
			var sshOpen = keyOpen || await ProbeTcpAsync(ip, SshPort, 700, ct);
			if (sshOpen)
			{
				list.Add(new DiscoveredTv(
					ip,
					keyOpen ? $"{labels[ip]} ({ip}) · Key Server BẬT" : $"{labels[ip]} ({ip}) · Dev Mode",
					keyOpen));
			}
			else
			{
				list.Add(new DiscoveredTv(ip, $"{labels[ip]} ({ip})", false));
			}
		}

		return list;
	}

	private static async Task<bool> ProbeTcpAsync(string host, int port, int timeoutMs, CancellationToken ct)
	{
		try
		{
			using var tcp = new TcpClient();
			using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
			cts.CancelAfter(timeoutMs);
			await tcp.ConnectAsync(host, port, cts.Token);
			return true;
		}
		catch
		{
			return false;
		}
	}

	private static string KeyCachePath(string tvIp)
	{
		var safe = Regex.Replace(tvIp.Trim(), @"[^0-9A-Za-z._-]", "_");
		var dir = Path.Combine(FileSystem.AppDataDirectory, "webos-keys");
		Directory.CreateDirectory(dir);
		return Path.Combine(dir, $"webos_rsa_{safe}");
	}

	public async Task<byte[]> FetchOrLoadPrivateKeyAsync(string tvIp, bool forceFetch, Action<string>? log = null, CancellationToken ct = default)
	{
		var cachePath = KeyCachePath(tvIp);
		if (!forceFetch && File.Exists(cachePath))
		{
			var cached = await File.ReadAllBytesAsync(cachePath, ct);
			if (cached.Length > 64)
				return cached;
		}

		var url = $"http://{tvIp.Trim()}:{KeyServerPort}/webos_rsa";
		log?.Invoke($"Đang tải khóa SSH từ Key Server ({url})...");
		try
		{
			using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
			cts.CancelAfter(TimeSpan.FromSeconds(8));
			var keyBytes = await Http.GetByteArrayAsync(url, cts.Token);
			if (keyBytes.Length < 64 || !Encoding.ASCII.GetString(keyBytes).Contains("PRIVATE KEY", StringComparison.OrdinalIgnoreCase))
				throw new InvalidOperationException("Key Server trả về dữ liệu không hợp lệ.");

			await File.WriteAllBytesAsync(cachePath, keyBytes, ct);
			log?.Invoke("Đã lấy và lưu khóa SSH từ TV LG thành công.");
			return keyBytes;
		}
		catch (Exception ex)
		{
			if (File.Exists(cachePath))
			{
				log?.Invoke("Không gọi được Key Server (9991), dùng khóa SSH đã lưu trước đó...");
				return await File.ReadAllBytesAsync(cachePath, ct);
			}
			throw new InvalidOperationException(
				$"Không tải được khóa SSH từ {tvIp}:9991. Hãy mở ứng dụng Developer Mode trên TV LG, bật 'Key Server' và đảm bảo điện thoại dùng chung Wi-Fi với TV. ({ex.Message})",
				ex);
		}
	}

	private static ConnectionInfo BuildConnectionInfo(string tvIp, string passphrase, byte[] keyBytes)
	{
		using var ms = new MemoryStream(keyBytes, writable: false);
		PrivateKeyFile keyFile;
		try
		{
			keyFile = new PrivateKeyFile(ms, passphrase.Trim());
		}
		catch (Exception ex)
		{
			throw new InvalidOperationException(
				$"Không giải mã được khóa SSH bằng Passphrase '{passphrase}'. Kiểm tra lại 6 ký tự Passphrase (có phân biệt chữ hoa) hiển thị trên TV LG. ({ex.Message})",
				ex);
		}

		var auth = new PrivateKeyAuthenticationMethod(SshUser, keyFile);
		var conn = new ConnectionInfo(tvIp.Trim(), SshPort, SshUser, auth)
		{
			Timeout = TimeSpan.FromSeconds(12)
		};
		return conn;
	}

	public async Task<ConnectionCheckResult> TestConnectionAsync(string tvIp, string passphrase, Action<string>? log = null, CancellationToken ct = default)
	{
		var keyBytes = await FetchOrLoadPrivateKeyAsync(tvIp, forceFetch: true, log: log, ct: ct);

		string? token = null;
		await Task.Run(() =>
		{
			log?.Invoke($"Đang kết nối SSH tới {tvIp}:{SshPort}...");
			var conn = BuildConnectionInfo(tvIp, passphrase, keyBytes);
			using var ssh = new SshClient(conn);
			ssh.Connect();
			if (!ssh.IsConnected)
				throw new InvalidOperationException("Không thể thiết lập phiên SSH tới TV LG.");

			var cmd = ssh.RunCommand("cat /var/luna/preferences/devmode_enabled 2>/dev/null || true");
			var raw = (cmd.Result ?? string.Empty).Trim();
			if (Regex.IsMatch(raw, "^[0-9A-Za-z]+$"))
				token = raw;

			ssh.Disconnect();
		}, ct);

		string? remaining = null;
		if (!string.IsNullOrEmpty(token))
		{
			remaining = await CheckDevModeRemainingAsync(token, ct);
			if (!string.IsNullOrEmpty(remaining))
				log?.Invoke($"Phiên Developer Mode còn lại: {remaining}");
		}

		var summary = string.IsNullOrEmpty(remaining)
			? $"Đã kết nối thành công TV LG ({tvIp})"
			: $"Đã kết nối TV LG ({tvIp}) · Phiên Dev Mode còn: {remaining}";
		return new ConnectionCheckResult(true, summary, remaining, token);
	}

	public async Task<string> ExtendDevModeSessionAsync(string tvIp, string passphrase, Action<string>? log = null, CancellationToken ct = default)
	{
		var keyBytes = await FetchOrLoadPrivateKeyAsync(tvIp, forceFetch: false, log: log, ct: ct);
		string token = string.Empty;

		await Task.Run(() =>
		{
			var conn = BuildConnectionInfo(tvIp, passphrase, keyBytes);
			using var ssh = new SshClient(conn);
			ssh.Connect();
			var cmd = ssh.RunCommand("cat /var/luna/preferences/devmode_enabled 2>/dev/null || true");
			token = (cmd.Result ?? string.Empty).Trim();
			ssh.Disconnect();
		}, ct);

		if (string.IsNullOrEmpty(token) || !Regex.IsMatch(token, "^[0-9A-Za-z]+$"))
			throw new InvalidOperationException("Không đọc được mã phiên Developer Mode trên TV LG.");

		log?.Invoke("Đang gửi yêu cầu gia hạn phiên Developer Mode tới máy chủ LG...");
		var resetUrl = $"https://developer.lge.com/secure/ResetDevModeSession.dev?sessionToken={Uri.EscapeDataString(token)}";
		var body = await Http.GetStringAsync(resetUrl, ct);
		using var doc = JsonDocument.Parse(body);
		var result = doc.RootElement.TryGetProperty("result", out var r) ? r.GetString() : null;
		var msg = doc.RootElement.TryGetProperty("errorMsg", out var m) ? m.GetString() : null;
		if (!string.Equals(result, "success", StringComparison.OrdinalIgnoreCase))
			throw new InvalidOperationException($"LG từ chối gia hạn: {msg ?? body}");

		var remaining = await CheckDevModeRemainingAsync(token, ct) ?? "999:59:59";
		log?.Invoke($"Đã gia hạn phiên Developer Mode thành công! Thời gian còn lại: {remaining}");
		return remaining;
	}

	private static async Task<string?> CheckDevModeRemainingAsync(string token, CancellationToken ct)
	{
		try
		{
			var url = $"https://developer.lge.com/secure/CheckDevModeSession.dev?sessionToken={Uri.EscapeDataString(token)}";
			using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
			cts.CancelAfter(TimeSpan.FromSeconds(8));
			var body = await Http.GetStringAsync(url, cts.Token);
			using var doc = JsonDocument.Parse(body);
			if (doc.RootElement.TryGetProperty("result", out var r) &&
				string.Equals(r.GetString(), "success", StringComparison.OrdinalIgnoreCase) &&
				doc.RootElement.TryGetProperty("errorMsg", out var m))
			{
				return m.GetString();
			}
		}
		catch
		{
			// best effort
		}
		return null;
	}

	public async Task<byte[]> DownloadIpkFromR2Async(WebosCatalogInfo catalog, Action<string>? log = null, CancellationToken ct = default)
	{
		log?.Invoke($"Đang tải {catalog.FileName} (v{catalog.Version}) từ Cloudflare R2...");
		var bytes = await Http.GetByteArrayAsync(catalog.DownloadUrl, ct);
		if (bytes.Length < 1024)
			throw new InvalidOperationException("Tệp .ipk tải về quá nhỏ hoặc không hợp lệ.");

		if (!string.IsNullOrWhiteSpace(catalog.Sha256))
		{
			var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
			if (!string.Equals(actual, catalog.Sha256.Trim().ToLowerInvariant(), StringComparison.Ordinal))
				throw new InvalidOperationException($"Sai mã kiểm tra SHA-256 của tệp .ipk (thực tế: {actual[..12]}...).");
			log?.Invoke($"Đã xác minh SHA-256 hợp lệ ({bytes.Length / 1024.0:0.0} KB).");
		}
		return bytes;
	}

	public async Task InstallIpkBytesAsync(
		string tvIp,
		string passphrase,
		byte[] ipkBytes,
		string? appIdToLaunch,
		Action<string>? log = null,
		CancellationToken ct = default)
	{
		var keyBytes = await FetchOrLoadPrivateKeyAsync(tvIp, forceFetch: false, log: log, ct: ct);

		await Task.Run(() =>
		{
			var conn = BuildConnectionInfo(tvIp, passphrase, keyBytes);
			using var ssh = new SshClient(conn);
			log?.Invoke($"Đang kết nối SSH tới TV LG ({tvIp}:{SshPort})...");
			ssh.Connect();
			if (!ssh.IsConnected)
				throw new InvalidOperationException("Không kết nối được SSH tới TV LG.");

			ssh.RunCommand("mkdir -p /media/developer/temp");

			// Upload via SFTP first; fall back to SSH stdin cat if SFTP subsystem is unavailable on older webOS.
			var uploaded = false;
			try
			{
				log?.Invoke($"Đang gửi gói cài đặt ({ipkBytes.Length / 1024.0:0.0} KB) lên TV qua SFTP...");
				using var sftp = new SftpClient(BuildConnectionInfo(tvIp, passphrase, keyBytes));
				sftp.Connect();
				using var uploadStream = new MemoryStream(ipkBytes, writable: false);
				sftp.UploadFile(uploadStream, RemoteTempIpk, canOverride: true);
				sftp.Disconnect();
				uploaded = true;
			}
			catch (Exception sftpEx)
			{
				log?.Invoke($"SFTP không khả dụng ({sftpEx.Message}), chuyển sang truyền trực tiếp qua SSH...");
			}

			if (!uploaded)
			{
				var b64 = Convert.ToBase64String(ipkBytes);
				// Write via chunked base64 decode on TV so binary bytes are 100% intact.
				ssh.RunCommand($"rm -f {RemoteTempIpk}.b64 {RemoteTempIpk}");
				const int chunkSize = 12000;
				for (int i = 0; i < b64.Length; i += chunkSize)
				{
					var chunk = b64.Substring(i, Math.Min(chunkSize, b64.Length - i));
					var res = ssh.RunCommand($"printf '%s' '{chunk}' >> {RemoteTempIpk}.b64");
					if (res.ExitStatus != 0)
						throw new InvalidOperationException($"Lỗi ghi gói lên TV: {res.Error}");
				}
				var dec = ssh.RunCommand($"base64 -d {RemoteTempIpk}.b64 > {RemoteTempIpk} && rm -f {RemoteTempIpk}.b64");
				if (dec.ExitStatus != 0)
					throw new InvalidOperationException($"Lỗi giải mã tệp .ipk trên TV: {dec.Error}");
			}

			log?.Invoke("Đang cài đặt ứng dụng trên TV LG (com.webos.appInstallService)...");
			var installJson = $"{{\"id\":\"com.ares.defaultName\",\"ipkUrl\":\"{RemoteTempIpk}\",\"subscribe\":true}}";
			var lunaCmd = $"luna-send-pub -i luna://com.webos.appInstallService/dev/install '{installJson}'";

			using var cmd = ssh.CreateCommand(lunaCmd);
			cmd.CommandTimeout = TimeSpan.FromMinutes(3);
			var asyncResult = cmd.BeginExecute();
			var installed = false;
			string? failureMsg = null;

			using (var reader = new StreamReader(cmd.OutputStream, Encoding.UTF8))
			{
				var deadline = DateTime.UtcNow.AddMinutes(3);
				while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
				{
					if (reader.EndOfStream)
					{
						if (asyncResult.IsCompleted) break;
						Thread.Sleep(120);
						continue;
					}

					var line = reader.ReadLine();
					if (string.IsNullOrWhiteSpace(line))
						continue;

					if (line.Contains("\"statusValue\"", StringComparison.OrdinalIgnoreCase) ||
						line.Contains("\"details\"", StringComparison.OrdinalIgnoreCase) ||
						line.Contains("\"errorText\"", StringComparison.OrdinalIgnoreCase))
					{
						var stateMatch = Regex.Match(line, "\"state\"\\s*:\\s*\"([^\"]+)\"");
						if (stateMatch.Success)
							log?.Invoke($"Tiến trình TV: {stateMatch.Groups[1].Value}");

						if (Regex.IsMatch(line, "\"state\"\\s*:\\s*\"installed\"", RegexOptions.IgnoreCase) ||
							line.Contains("\"statusValue\":30", StringComparison.OrdinalIgnoreCase) ||
							line.Contains("\"statusValue\": 30", StringComparison.OrdinalIgnoreCase))
						{
							installed = true;
							break;
						}

						if (line.Contains("FAILED", StringComparison.OrdinalIgnoreCase) ||
							line.Contains("\"returnValue\":false", StringComparison.OrdinalIgnoreCase) ||
							line.Contains("\"returnValue\": false", StringComparison.OrdinalIgnoreCase))
						{
							failureMsg = line;
							break;
						}
					}
				}
			}

			try { cmd.CancelAsync(); } catch { /* ignore */ }
			try { ssh.RunCommand($"rm -f {RemoteTempIpk}"); } catch { /* ignore */ }

			if (!string.IsNullOrEmpty(failureMsg))
				throw new InvalidOperationException($"TV báo lỗi cài đặt: {failureMsg}");
			if (!installed)
				throw new InvalidOperationException("Hết thời gian chờ phản hồi cài đặt từ TV LG.");

			log?.Invoke("Cài đặt hoàn tất trên TV LG!");

			if (!string.IsNullOrWhiteSpace(appIdToLaunch))
			{
				log?.Invoke($"Đang mở ứng dụng {appIdToLaunch} trên TV...");
				var launch = ssh.RunCommand(
					$"luna-send-pub -n 1 luna://com.webos.applicationManager/launch '{{\"id\":\"{appIdToLaunch}\",\"subscribe\":false}}'");
				if (!string.IsNullOrWhiteSpace(launch.Result) && launch.Result.Contains("\"returnValue\":true", StringComparison.OrdinalIgnoreCase))
					log?.Invoke("Đã mở XemPhim trên TV LG!");
			}

			ssh.Disconnect();
		}, ct);
	}

	public async Task LaunchAppAsync(string tvIp, string passphrase, string appId, Action<string>? log = null, CancellationToken ct = default)
	{
		var keyBytes = await FetchOrLoadPrivateKeyAsync(tvIp, forceFetch: false, log: log, ct: ct);
		await Task.Run(() =>
		{
			var conn = BuildConnectionInfo(tvIp, passphrase, keyBytes);
			using var ssh = new SshClient(conn);
			ssh.Connect();
			var res = ssh.RunCommand(
				$"luna-send-pub -n 1 luna://com.webos.applicationManager/launch '{{\"id\":\"{appId}\",\"subscribe\":false}}'");
			ssh.Disconnect();
			if (res.Result.Contains("\"returnValue\":false", StringComparison.OrdinalIgnoreCase))
				throw new InvalidOperationException($"Không mở được ứng dụng {appId}: {res.Result}");
			log?.Invoke($"Đã gửi lệnh mở {appId} lên TV LG.");
		}, ct);
	}
}
