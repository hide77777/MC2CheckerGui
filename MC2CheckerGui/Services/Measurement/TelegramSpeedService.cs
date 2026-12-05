using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TL;
using WTelegram;

namespace MC2CheckerGui.Services.Measurement;

/// <summary>SOCKS5 経由の MTProto Telegram 実メディアダウンロード速度計測サービス。</summary>
public static class TelegramSpeedService
{
    /// <summary>指定された公開チャンネルメッセージのメディアを 5 秒間バースト受信して速度を計測する。</summary>
    public static async Task<(bool Ok, double AvgMbs, double PeakMbs, double TotalMb, double LatencySec, int DcId, string ErrorDetail)>
        MeasureMediaAsync(
            string apiId,
            string apiHash,
            string phone,
            string messageUrl,
            string toolsDir,
            string tgSessionPath,
            int localProxyPort,
            Func<string, string, string?> promptCallback,
            CancellationToken ct,
            Action<string>? onStatus = null)
    {
        var linkMatch = MeasurementPatterns.TgLinkRegex().Match(messageUrl);
        if (!linkMatch.Success)
            return (false, 0, 0, 0, 0, 0, LocalizationService.Get("Detail_TgUrlInvalid"));

        string channelUsername = linkMatch.Groups[1].Value;
        int messageId = int.Parse(linkMatch.Groups[2].Value);

        Directory.CreateDirectory(toolsDir);
        WTelegram.Helpers.Log = (_, _) => { };

        string? ConfigProvider(string what) => what switch
        {
            "api_id" => apiId,
            "api_hash" => apiHash,
            "phone_number" => phone,
            "session_pathname" => tgSessionPath,
            "verification_code" => promptCallback(LocalizationService.Get("Tg_CodeTitle"), LocalizationService.Get("Tg_CodePrompt")),
            "password" => promptCallback(LocalizationService.Get("Tg_2faTitle"), LocalizationService.Get("Tg_2faPrompt")),
            _ => null
        };

        using var client = new Client(ConfigProvider);
        client.TcpHandler = async (host, port) =>
        {
            try
            {
                onStatus?.Invoke(LocalizationService.Format("Status_TgSocksConnectingFmt", host, port));
                var tcp = await ConnectSocks5Async("127.0.0.1", localProxyPort, host, port, ct).ConfigureAwait(false);
                onStatus?.Invoke(LocalizationService.Format("Status_TgHandshakeFmt", host));
                return tcp;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && !host.Contains(':'))
            {
                string? ipv6Host = MapIpv4ToIpv6(host);
                if (!string.IsNullOrEmpty(ipv6Host))
                {
                    onStatus?.Invoke(LocalizationService.Format("Status_TgIpv6FallbackFmt", ex.Message, ipv6Host, port));
                    var tcp6 = await ConnectSocks5Async("127.0.0.1", localProxyPort, ipv6Host, port, ct).ConfigureAwait(false);
                    onStatus?.Invoke(LocalizationService.Format("Status_TgIpv6HandshakeFmt", ipv6Host));
                    return tcp6;
                }
                throw;
            }
        };

        long connectStartTs = Stopwatch.GetTimestamp();
        try
        {
            using var loginCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            loginCts.CancelAfter(TimeSpan.FromSeconds(4));

            onStatus?.Invoke(LocalizationService.Get("Status_TgCheckingLogin"));
            await client.LoginUserIfNeeded().WaitAsync(loginCts.Token).ConfigureAwait(false);

            double latencySec = Math.Round(Stopwatch.GetElapsedTime(connectStartTs).TotalSeconds, 2);

            onStatus?.Invoke(LocalizationService.Format("Status_TgFetchingMsgFmt", channelUsername, messageId));
            var resolved = await client.Contacts_ResolveUsername(channelUsername).WaitAsync(loginCts.Token).ConfigureAwait(false);
            if (resolved.Chat is not TL.Channel channel)
                return (false, 0, 0, 0, 0, 0, LocalizationService.Get("Detail_TgChannelNotFound"));

            var msgBase = await client.Channels_GetMessages(channel, new InputMessageID { id = messageId }).WaitAsync(loginCts.Token).ConfigureAwait(false);
            var msg = msgBase.Messages.OfType<Message>().FirstOrDefault();
            if (msg?.media is not MessageMediaDocument { document: TL.Document doc })
                return (false, 0, 0, 0, 0, 0, LocalizationService.Get("Detail_TgNoMedia"));

            using var burstStream = new BurstMeasureStream(MeasurementPatterns.BurstDurationSeconds, ct);
            try
            {
                onStatus?.Invoke(LocalizationService.Format("Status_TgDownloadingFmt", doc.dc_id));
                await client.DownloadFileAsync(doc, burstStream).ConfigureAwait(false);
            }
            catch (BurstCompletedException) { }

            if (burstStream.TotalBytes > 102400)
            {
                double elapsed = Math.Max(burstStream.ElapsedSeconds, 0.2);
                double avgMbs = Math.Round((burstStream.TotalBytes / elapsed) / 1048576.0, 2);
                double peakMbs = Math.Round(Math.Max(burstStream.PeakMbs, avgMbs), 2);
                double totalMb = Math.Round(burstStream.TotalBytes / 1048576.0, 1);
                return (true, avgMbs, peakMbs, totalMb, latencySec, doc.dc_id, "");
            }

            return (false, 0, 0, 0, 0, doc.dc_id, LocalizationService.Get("Detail_TgRecvTimeout"));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException)
        {
            return (false, 0, 0, 0, 0, 0, LocalizationService.Get("Detail_TgConnTimeout"));
        }
        catch (Exception ex)
        {
            return (false, 0, 0, 0, 0, 0, LocalizationService.Format("Detail_TgMtprotoErrFmt", ex.Message));
        }
    }

    private static string? MapIpv4ToIpv6(string ipv4Host) => ipv4Host switch
    {
        "149.154.175.50" or "149.154.175.53" => "2001:b28:f23d:f001::a",
        "149.154.167.50" or "149.154.167.51" or "149.154.167.41" => "2001:67c:4e8:f002::a",
        "149.154.175.100" => "2001:b28:f23d:f003::a",
        "149.154.167.91" or "149.154.167.92" => "2001:67c:4e8:f004::a",
        "91.108.56.130" or "91.108.56.100" or "91.108.56.149" => "2001:b28:f23f:f005::a",
        _ => null
    };

    private static async Task<TcpClient> ConnectSocks5Async(string proxyHost, int proxyPort, string targetHost, int targetPort, CancellationToken ct)
    {
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(3));
        var token = connectCts.Token;

        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(proxyHost, proxyPort, token).ConfigureAwait(false);
            var stream = tcp.GetStream();

            await stream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, token).ConfigureAwait(false);
            var greet = new byte[2];
            await stream.ReadExactlyAsync(greet, token).ConfigureAwait(false);
            if (greet[0] != 0x05 || greet[1] != 0x00) throw new IOException("SOCKS5 auth failed");

            var hostBytes = Encoding.UTF8.GetBytes(targetHost);
            var req = new byte[4 + 1 + hostBytes.Length + 2];
            req[0] = 0x05; req[1] = 0x01; req[2] = 0x00; req[3] = 0x03;
            req[4] = (byte)hostBytes.Length;
            Buffer.BlockCopy(hostBytes, 0, req, 5, hostBytes.Length);
            req[^2] = (byte)(targetPort >> 8);
            req[^1] = (byte)(targetPort & 0xFF);

            await stream.WriteAsync(req, token).ConfigureAwait(false);

            var resp = new byte[10];
            await stream.ReadExactlyAsync(resp.AsMemory(0, 4), token).ConfigureAwait(false);
            if (resp[1] != 0x00) throw new IOException($"SOCKS5 connection rejected (0x{resp[1]:X2})");

            int addrLen = resp[3] switch { 0x01 => 4, 0x04 => 16, _ => 0 };
            if (resp[3] == 0x03)
            {
                var lenBuf = new byte[1];
                await stream.ReadExactlyAsync(lenBuf, token).ConfigureAwait(false);
                addrLen = lenBuf[0];
            }
            if (addrLen + 2 > 0)
            {
                var discard = new byte[addrLen + 2];
                await stream.ReadExactlyAsync(discard, token).ConfigureAwait(false);
            }
            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    private sealed class BurstCompletedException : Exception { }

    private sealed class BurstMeasureStream : Stream
    {
        private readonly double _durationSec;
        private readonly CancellationToken _ct;
        private long _startTs;
        private long _prevBytes;
        private double _prevSec;

        public long TotalBytes { get; private set; }
        public double PeakMbs { get; private set; }
        public double ElapsedSeconds => _startTs == 0 ? 0 : Stopwatch.GetElapsedTime(_startTs).TotalSeconds;

        public BurstMeasureStream(double durationSec, CancellationToken ct)
        {
            _durationSec = durationSec;
            _ct = ct;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            _ct.ThrowIfCancellationRequested();
            if (_startTs == 0) _startTs = Stopwatch.GetTimestamp();

            TotalBytes += count;
            double curSec = Stopwatch.GetElapsedTime(_startTs).TotalSeconds;
            double dt = curSec - _prevSec;
            if (dt >= 0.15)
            {
                long db = TotalBytes - _prevBytes;
                if (db > 0)
                {
                    double sample = (db / dt) / 1048576.0;
                    if (sample > PeakMbs) PeakMbs = sample;
                }
                _prevBytes = TotalBytes;
                _prevSec = curSec;
            }

            if (curSec >= _durationSec) throw new BurstCompletedException();
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => TotalBytes;
        public override long Position { get => TotalBytes; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) { }
    }
}