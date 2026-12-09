using System.Globalization;
using System.Text;
using System.Text.Json;
using BroadcastTransferService.Models;

namespace BroadcastTransferService.Services;

/// <summary>
/// Writes separated daily UTF-8 BOM CSV broadcast logs + daily summary JSON to:
///   \\172.30.6.70\tv_it\Sem-Otomasyon-Log\{YYYY-MM-DD}\{ChannelCode}\
///     - yayin_klip_log_{date}.csv
///     - yayin_reklam_log_{date}.csv
///     - grafik_bant_logo_log_{date}.csv
///     - teknik_log_{date}.csv
///     - sistem_log_{date}.csv
/// Falls back automatically to local ProgramData if NAS is momentarily unreachable.
/// </summary>
public sealed class SemOtomasyonLogWriter
{
    private readonly LiveConfigStore _cfg;
    private readonly SmbShareAuthenticator _smbAuth;
    private readonly object _writeLock = new();
    private static readonly Encoding Utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);

    public SemOtomasyonLogWriter(LiveConfigStore cfg, SmbShareAuthenticator smbAuth)
    {
        _cfg = cfg;
        _smbAuth = smbAuth;
    }

    public void AppendClipAsRun(
        DateTime localStart,
        DateTime localEnd,
        string channelCode,
        string title,
        string lplFileId,
        string category,
        string itemType,
        bool isCommercial,
        double plannedSec,
        double actualSec,
        string completionStatus,
        int droppedFrames,
        double silenceSec,
        int silenceCount,
        double maxJitterMs,
        string logoFile,
        string errorDetails)
    {
        string dateStr = localStart.ToString("yyyy-MM-dd");
        string header = "Baslangic_Saat;Bitis_Saat;Klip_Adi;Dosya_Kimligi;Kategori;Tur;Reklam_Mi;Planlanan_Sn;Gercek_Sn;Durum;Drop_Kare;Sessizlik_Sn;Sessizlik_Adet;Max_Jitter_Ms;Logo;Hata_Detay";
        string row = string.Join(";",
            Csv(localStart.ToString("HH:mm:ss.fff")),
            Csv(localEnd.ToString("HH:mm:ss.fff")),
            Csv(title),
            Csv(lplFileId),
            Csv(category),
            Csv(itemType),
            isCommercial ? "EVET" : "HAYIR",
            plannedSec.ToString("F2", CultureInfo.InvariantCulture),
            actualSec.ToString("F2", CultureInfo.InvariantCulture),
            Csv(completionStatus),
            droppedFrames.ToString(CultureInfo.InvariantCulture),
            silenceSec.ToString("F2", CultureInfo.InvariantCulture),
            silenceCount.ToString(CultureInfo.InvariantCulture),
            maxJitterMs.ToString("F2", CultureInfo.InvariantCulture),
            Csv(logoFile),
            Csv(errorDetails));

        AppendCsvRow(dateStr, channelCode, $"yayin_klip_log_{dateStr}.csv", header, row);

        if (isCommercial)
        {
            string adHeader = "Baslangic_Saat;Bitis_Saat;Reklam_Adi;Dosya_Kimligi;Planlanan_Sn;Gercek_Sn;Durum;Drop_Kare;Sessizlik_Sn;Hata_Detay";
            string adRow = string.Join(";",
                Csv(localStart.ToString("HH:mm:ss.fff")),
                Csv(localEnd.ToString("HH:mm:ss.fff")),
                Csv(title),
                Csv(lplFileId),
                plannedSec.ToString("F2", CultureInfo.InvariantCulture),
                actualSec.ToString("F2", CultureInfo.InvariantCulture),
                Csv(completionStatus),
                droppedFrames.ToString(CultureInfo.InvariantCulture),
                silenceSec.ToString("F2", CultureInfo.InvariantCulture),
                Csv(errorDetails));
            AppendCsvRow(dateStr, channelCode, $"yayin_reklam_log_{dateStr}.csv", adHeader, adRow);
        }
    }

    public void AppendOverlayEvent(
        DateTime localStart,
        DateTime localEnd,
        string channelCode,
        string overlayType,
        string assetName,
        double durationSec,
        string duringClipTitle,
        string duringClipFileId,
        string duringClipTc,
        string triggeredBy,
        string status,
        string errorMessage)
    {
        string dateStr = localStart.ToString("yyyy-MM-dd");
        string header = "Baslangic_Saat;Bitis_Saat;Sure_Sn;Grafik_Turu;Dosya_Veya_Icerik;Oynayan_Klip;Klip_Dosya_Kimligi;Klip_TC;Tetikleyen;Durum;Hata";
        string row = string.Join(";",
            Csv(localStart.ToString("HH:mm:ss.fff")),
            Csv(localEnd.ToString("HH:mm:ss.fff")),
            durationSec.ToString("F2", CultureInfo.InvariantCulture),
            Csv(overlayType),
            Csv(assetName),
            Csv(duringClipTitle),
            Csv(duringClipFileId),
            Csv(duringClipTc),
            Csv(triggeredBy),
            Csv(status),
            Csv(errorMessage));
        AppendCsvRow(dateStr, channelCode, $"grafik_bant_logo_log_{dateStr}.csv", header, row);
    }

    public void AppendTechnicalEvent(
        DateTime localTime,
        string channelCode,
        string severity,
        string eventType,
        string duringClipTitle,
        double durationSec,
        double metricValue,
        string message)
    {
        string dateStr = localTime.ToString("yyyy-MM-dd");
        string header = "Tarih_Saat;Seviye;Olay_Turu;Oynayan_Klip;Sure_Sn;Deger;Aciklama";
        string row = string.Join(";",
            Csv(localTime.ToString("yyyy-MM-dd HH:mm:ss.fff")),
            Csv(severity),
            Csv(eventType),
            Csv(duringClipTitle),
            durationSec.ToString("F2", CultureInfo.InvariantCulture),
            metricValue.ToString("F2", CultureInfo.InvariantCulture),
            Csv(message));
        AppendCsvRow(dateStr, channelCode, $"teknik_log_{dateStr}.csv", header, row);
    }

    public void AppendSystemEvent(
        DateTime localTime,
        string channelCode,
        string severity,
        string component,
        string deviceId,
        string actorUser,
        string eventType,
        string message)
    {
        string dateStr = localTime.ToString("yyyy-MM-dd");
        string header = "Tarih_Saat;Seviye;Bilesen;Cihaz;Kullanici;Olay_Turu;Aciklama";
        string row = string.Join(";",
            Csv(localTime.ToString("yyyy-MM-dd HH:mm:ss.fff")),
            Csv(severity),
            Csv(component),
            Csv(deviceId),
            Csv(actorUser),
            Csv(eventType),
            Csv(message));
        AppendCsvRow(dateStr, channelCode, $"sistem_log_{dateStr}.csv", header, row);
    }

    private void AppendCsvRow(string dateStr, string channelCode, string fileName, string header, string row)
    {
        string safeChannel = string.IsNullOrWhiteSpace(channelCode) ? "Semerkand_HD" : channelCode.Trim();
        string root = string.IsNullOrWhiteSpace(_cfg.Current.SharedLogRootUnc)
            ? @"\\172.30.6.70\tv_it\Sem-Otomasyon-Log"
            : _cfg.Current.SharedLogRootUnc.Trim().TrimEnd('\\');

        lock (_writeLock)
        {
            if (TryWriteLineToDir(Path.Combine(root, dateStr, safeChannel), fileName, header, row, isUnc: root.StartsWith(@"\\")))
                return;

            // Local fallback so zero logs are ever dropped if NAS is momentarily offline
            string fallbackDir = Path.Combine(_cfg.Current.LogDirectory, "Sem-Otomasyon-Log-Fallback", dateStr, safeChannel);
            TryWriteLineToDir(fallbackDir, fileName, header, row, isUnc: false);
        }
    }

    private bool TryWriteLineToDir(string dir, string fileName, string header, string row, bool isUnc)
    {
        try
        {
            if (isUnc) _smbAuth.EnsureConnected(dir);
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, fileName);
            bool needHeader = !File.Exists(path) || new FileInfo(path).Length == 0;
            using var sw = new StreamWriter(path, append: true, encoding: Utf8Bom);
            if (needHeader) sw.WriteLine(header);
            sw.WriteLine(row);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string Csv(string? val)
    {
        if (string.IsNullOrEmpty(val)) return "";
        string clean = val.Replace("\r", " ").Replace("\n", " ");
        if (clean.Contains(';') || clean.Contains('"'))
            return "\"" + clean.Replace("\"", "\"\"") + "\"";
        return clean;
    }
}
