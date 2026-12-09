# Semerkand-TV Playout v2.0 — Web Portal API & Entegrasyon Dokümantasyonu

Bu doküman, mevcut web sitenizin **Semerkand-TV Yayın Otomasyon Altyapısı (`192.168.100.82:8090`)** ile haberleşmesi için tüm REST API uç noktalarını, WebSocket canlı akışını, kimlik doğrulama kurallarını, örnek JSON yanıtlarını, CSV dosya yapısını ve hazır kod örneklerini içerir.

---

## 1. Bağlantı ve Kimlik Doğrulama

| Parametre | Değer |
|---|---|
| **Base URL** | `http://192.168.100.82:8090` |
| **İnteraktif API Dokümantasyonu (Swagger)** | `http://192.168.100.82:8090/docs` |
| **OpenAPI JSON Şeması** | `http://192.168.100.82:8090/openapi.json` |
| **Canlı WebSocket** | `ws://192.168.100.82:8090/api/v1/ws/live?api_key=<WEB_READ_API_KEY>` |
| **Fiziksel Günlük Log Paylaşımı (SMB)** | `\\172.30.6.70\tv_it\Sem-Otomasyon-Log\{YYYY-MM-DD}\{Kanal}\` |

### HTTP Header (Tüm Korumalı Uçlarda Zorunlu)
```http
X-API-Key: <WEB_READ_API_KEY>
```

### API Anahtar Rolleri (`192.168.100.82:/opt/broadcast-orchestrator/.env`)
- **`WEB_READ_API_KEY`** *(Web Siteniz için önerilen)*: Tüm raporları, cihaz durumlarını, listeleri, transferleri, logları ve WebSocket canlı akışını **salt-okunur (READ-ONLY)** okuyabilir; canlı yayına veya kuyruğa müdahale edemez.
- **`ADMIN_API_KEY`**: Yalnızca yönetim panelinde kullanıcı ekleme/düzenleme (`POST/PATCH /api/v1/users`) veya yeni cihaz (`207` yedek vb.) kaydı için kullanılır.

> **Güvenlik Notu:** API anahtarını tarayıcı JavaScript koduna doğrudan gömmek yerine web sitenizin sunucu tarafı (PHP / Node / ASP.NET / Python backend) üzerinden proxy ederek çağırmanız önerilir.

---

## 2. REST API Uç Noktaları

### 2.1. Sistem Sağlığı ve Yönetici Özeti (Dashboard)

#### `GET /api/v1/health` *(API Key gerektirmez)*
API ve PostgreSQL canlılık kontrolü.
```json
{
  "status": "ok",
  "db": "ok",
  "ws_clients": 2,
  "server_time": "2026-12-09T08:30:06.451875+00:00"
}
```

#### `GET /api/v1/reports/overview`
Web sitesinin **ana canlı izleme panosu (Dashboard)** için tek istekte tüm özet veriyi döner.
- **Query Parametreleri:**
  - `broadcast_date` *(opsiyonel, `YYYY-MM-DD`, varsayılan bugün)*
  - `channel_code` *(opsiyonel, varsayılan `Semerkand_HD`)*
- **Örnek İstek:**
  `GET http://192.168.100.82:8090/api/v1/reports/overview?broadcast_date=2026-12-09&channel_code=Semerkand_HD`
- **Örnek Yanıt:**
```json
{
  "broadcast_date": "2026-12-09",
  "channel_code": "Semerkand_HD",
  "devices": [
    {
      "device_id": "playout-206-master",
      "display_name": "Dell EMC Playout Master (206)",
      "device_type": "ENGINE",
      "role": "MASTER",
      "ip_address": "192.168.3.206",
      "status": "ONLINE",
      "last_seen_at": "2026-12-09T08:29:50+00:00",
      "telemetry_json": {
        "transport_state": "PLAYING",
        "active_item_title": "hacegan_sohbetleri_25_aydin_060124_p1",
        "program_tc": "00:06:13:16",
        "clip_remaining_tc": "00:18:06:04",
        "genlock_locked": true,
        "output_dropped_frames": 0,
        "process_cpu_percent": 1.7,
        "process_ram_mb": 1281.9,
        "clips_disk_free_gb": 1916.52,
        "clips_disk_total_gb": 13409.9
      }
    }
  ],
  "as_run": {
    "total_plays": 142,
    "commercial_plays": 38,
    "total_air_sec": 41250.4,
    "commercial_air_sec": 1140.0,
    "anomaly_plays": 1,
    "dropped_frames": 0,
    "silence_sec": 0.0
  },
  "overlays": [
    { "overlay_type": "BANNER", "cnt": 24, "total_sec": 360.0 },
    { "overlay_type": "LOGO", "cnt": 18, "total_sec": 41200.0 },
    { "overlay_type": "CLOCK", "cnt": 4, "total_sec": 7200.0 },
    { "overlay_type": "IMSAKIYE", "cnt": 2, "total_sec": 1800.0 }
  ],
  "technical_alarms_count": 0,
  "system_warnings_count": 0,
  "transfers": {
    "COMPLETED": 12,
    "ALREADY_EXISTS": 148,
    "COPYING": 1
  }
}
```

---

### 2.2. Günlük Klip Yayın Logları

#### `GET /api/v1/reports/daily-clips`
Günde hangi klibin **kaç defa oynadığını, toplam yayın süresini, yarısında atlanıp atlanmadığını, drop/sessizlik/jitter** verilerini hem özet hem satır satır döner.
- **Query Parametreleri:**
  - `broadcast_date` (`YYYY-MM-DD`, varsayılan bugün)
  - `channel_code` (varsayılan `Semerkand_HD`)
  - `include_commercials` (`true` | `false`, varsayılan `true`)
- **Örnek Yanıt:**
```json
{
  "broadcast_date": "2026-12-09",
  "channel_code": "Semerkand_HD",
  "total_events": 142,
  "total_duration_sec": 41250.4,
  "summary": [
    {
      "lpl_file_id": "SEMERKAND_intro_v3_2014",
      "title": "SEMERKAND_intro_v3_2014",
      "category": "Jenerik",
      "is_commercial": false,
      "play_count": 6,
      "total_duration_sec": 156.72,
      "completed_count": 6,
      "skipped_early_count": 0,
      "anomaly_count": 0,
      "dropped_frames_total": 0,
      "silence_sec_total": 0.0,
      "silence_count_total": 0,
      "max_jitter_ms": 1.24
    }
  ],
  "events": [
    {
      "id": 105,
      "title": "hacegan_sohbetleri_25_aydin_060124_p1",
      "lpl_file_id": "hacegan_sohbetleri_25_aydin_060124_p1",
      "item_type": "CLIP",
      "is_commercial": false,
      "logo_file": "Semerkand_Tv_Logo_Corner_HD.mov",
      "started_at": "2026-12-09T08:10:00.120000+00:00",
      "ended_at": "2026-12-09T08:34:20.040000+00:00",
      "planned_duration_sec": 1460.0,
      "actual_duration_sec": 1459.92,
      "completion_status": "COMPLETED",
      "dropped_frames": 0,
      "audio_silence_sec": 0.0,
      "audio_silence_count": 0,
      "max_jitter_ms": 0.85,
      "error_details": ""
    }
  ]
}
```
> **`completion_status` Değerleri:** `COMPLETED` (tam oynadı), `SKIPPED_EARLY` (yarısında atlandı), `FILE_MISSING` (eksik dosya), `DECODE_ERROR` (okuma hatası), `ABORTED_LIVE` (canlı yayınla kesildi), `ABORTED_SLATE` (acil ekranla kesildi).

---

### 2.3. Günlük Reklam Raporu (Proof-of-Play)

#### `GET /api/v1/reports/daily-commercials`
Reklamların **hangi saat:dakika:saniyede girdiği (`air_times`), günde kaç defa yayınlandığı, toplam gösterim süresi ve eksik/atlanan/hatalı reklam olup olmadığı** bilgisini döner.
- **Query Parametreleri:** `broadcast_date`, `channel_code`
- **Örnek Yanıt:**
```json
{
  "broadcast_date": "2026-12-09",
  "channel_code": "Semerkand_HD",
  "total_commercial_plays": 38,
  "unique_commercials": 9,
  "total_duration_sec": 1140.0,
  "anomalies_count": 0,
  "by_commercial": [
    {
      "lpl_file_id": "REKLAM_ORNEK_30SN",
      "title": "REKLAM_ORNEK_30SN",
      "play_count": 5,
      "total_duration_sec": 150.0,
      "air_times": ["08:15:12", "10:42:05", "13:20:33", "16:05:18", "19:45:00"],
      "completed_count": 5,
      "skipped_early_count": 0,
      "error_count": 0,
      "dropped_frames_total": 0,
      "silence_sec_total": 0.0
    }
  ],
  "events": [ /* saat:dk:sn bazlı tüm reklam oynama satırları */ ]
}
```

---

### 2.4. Grafik Logları (Bant Reklam, Logo, Saat, İmsakiye, Altyazı)

#### `GET /api/v1/reports/daily-overlays`
Hangi bant reklamın, logonun, saatin, imsakiyenin veya altyazının **hangi saat:dakika:saniyede, kaç defa, toplam kaç saniye ve HANGİ KLİP OYNARKEN girdiği** bilgisini döner.
- **Query Parametreleri:**
  - `broadcast_date` (`YYYY-MM-DD`)
  - `channel_code` (varsayılan `Semerkand_HD`)
  - `overlay_type` *(opsiyonel: `BANNER` | `LOGO` | `CLOCK` | `IMSAKIYE` | `SUBTITLE` — boş bırakılırsa hepsi döner)*
- **Örnek İstek (Sadece Bant Reklamlar):**
  `GET http://192.168.100.82:8090/api/v1/reports/daily-overlays?broadcast_date=2026-12-09&overlay_type=BANNER`
- **Örnek Yanıt:**
```json
{
  "broadcast_date": "2026-12-09",
  "channel_code": "Semerkand_HD",
  "overlay_type": "BANNER",
  "total_events": 12,
  "by_asset": [
    {
      "overlay_type": "BANNER",
      "asset_name": "Sponsor_Bant_HD.mov",
      "play_count": 4,
      "total_duration_sec": 60.0,
      "air_times": ["09:12:10", "11:45:02", "14:30:15", "18:10:44"],
      "during_clips": [
        "hacegan_sohbetleri_25_aydin_060124_p1",
        "tefsiri_mevakib_21_310324_revize"
      ],
      "error_count": 0
    }
  ],
  "events": [
    {
      "id": 44,
      "overlay_type": "BANNER",
      "asset_name": "Sponsor_Bant_HD.mov",
      "started_at": "2026-12-09T06:12:10+00:00",
      "ended_at": "2026-12-09T06:12:25+00:00",
      "duration_sec": 15.0,
      "during_clip_title": "hacegan_sohbetleri_25_aydin_060124_p1",
      "during_clip_file_id": "hacegan_sohbetleri_25_aydin_060124_p1",
      "during_clip_tc": "00:12:10:04",
      "triggered_by": "OPERATOR",
      "status": "OK",
      "error_message": ""
    }
  ]
}
```

---

### 2.5. Teknik Kalite & Donanım Alarmları

#### `GET /api/v1/reports/daily-technical`
Drop kare, ses sessizliği (`< -52 dBFS`), A/V kayma (jitter), Genlock kilidi kopması, SDI giriş kaybı, Bypass rölesi, disk/CPU alarmları.
- **Query Parametreleri:** `broadcast_date`, `channel_code`
- **Olay Türleri (`event_type`):** `FRAME_DROP`, `AUDIO_SILENCE`, `SYNC_JITTER`, `GENLOCK_UNLOCK`, `SDI_INPUT_LOST`, `BYPASS_RELAY`, `DECODER_ERROR`, `FILE_MISSING`, `DISK_LOW`, `CPU_HIGH`
- **Yanıt Alanları:** `summary_by_type` (tür bazlı adet/toplam süre/en yüksek değer) + `events` (kronolojik liste, `during_clip_title` dahil).

---

### 2.6. Sistem, Cihaz ve Controller Logları

#### `GET /api/v1/reports/daily-system`
Controller sağlık kontrolleri, servis başlangıçları, motor bağlantı kesintileri ve sistem uyarıları.
- **Query Parametreleri:** `broadcast_date`, `component` *(opsiyonel: `CONTROLLER` | `TRANSFER_SERVICE` | `ENGINE` | `ORCHESTRATOR`)*

#### `GET /api/v1/devices`
Tüm kayıtlı sunucular (`playout-206-master`, `transfer-202`, MCR Controller'lar ve ileride `playout-207-backup`) ile anlık `telemetry_json` bilgileri.
- **Query Parametreleri:** `device_type` (`ENGINE` | `TRANSFER_SERVICE` | `CONTROLLER`), `channel_code`, `active_only` (`true`)

#### `GET /api/v1/playlists` ve `GET /api/v1/playlists/{broadcast_date}/{channel_code}`
Günlük yayın listesi versiyonları ve satır bazlı dosya/yayın durumları (`READY` / `MISSING` / `ON_AIR` / `DONE`).
- **Örnek:** `GET /api/v1/playlists/2026-12-09/Semerkand_HD?list_code=A`

#### `GET /api/v1/transfers`
Dosya transfer kuyruğu ve geçmişi.
- **Query Parametreleri:** `broadcast_date`, `channel_code`, `target_device_id`, `status` *(virgülle çoklu: `COPYING,QUEUED,FAILED_RETRY,DEAD_LETTER`)*, `limit` (1..1000)

#### `GET /api/v1/audit`
Operatör ve sistem denetim izi (`severity`, `category`, `device`, `limit`).

---

### 2.7. Kullanıcı Yönetimi

| Metot & Yol | Rol | Açıklama |
|---|---|---|
| `GET /api/v1/users` | `web`, `admin` | Kullanıcı listesini döner (şifre hash'i dönmez) |
| `POST /api/v1/users` | `admin` | Yeni kullanıcı oluşturur (`username`, `full_name`, `email`, `role`: `ADMIN`/`MCR_OPERATOR`/`VIEWER`, `password`) |
| `PATCH /api/v1/users/{user_id}` | `admin` | Kullanıcı bilgisi, rolü, aktiflik veya şifresini günceller |

---

## 3. Canlı WebSocket Akışı (Gerçek Zamanlı Güncelleme)

- **URL:** `ws://192.168.100.82:8090/api/v1/ws/live?api_key=<WEB_READ_API_KEY>`
- **Keepalive:** İstemci her 30 saniyede `"ping"` metni gönderir, sunucu `{"type":"pong","ts":"..."}` döner.
- **Sunucudan Gelen Olay Tipleri (`type`):**
  - `connected` — bağlantı onaylandı
  - `device.updated` — `206`, `202` veya Controller heartbeat/telemetri güncellendi
  - `as_run.logged` — yeni bir klip veya reklam yayını tamamlandı/kaydedildi
  - `overlay.logged` — bant reklam, logo, saat, imsakiye veya altyazı kaydedildi
  - `technical.logged` — yeni teknik alarm (drop, sessizlik, jitter, genlock vb.)
  - `transfer.updated` — dosya transfer durumu/ilerlemesi güncellendi
  - `playlist.synced` — yeni günlük yayın listesi yüklendi/değişti

---

## 4. Fiziksel Günlük Log Dosyaları (`172.30.6.70`)

`192.168.3.202` servisi, tüm kayıtları veritabanına ek olarak eşzamanlı biçimde UTF-8 BOM `;` ayraçlı CSV dosyaları olarak yazar:
`\\172.30.6.70\tv_it\Sem-Otomasyon-Log\{YYYY-MM-DD}\{Kanal}\`

| Dosya Adı | Sütunlar |
|---|---|
| `yayin_klip_log_YYYY-MM-DD.csv` | `Baslangic_Saat;Bitis_Saat;Klip_Adi;Dosya_Kimligi;Kategori;Tur;Reklam_Mi;Planlanan_Sn;Gercek_Sn;Durum;Drop_Kare;Sessizlik_Sn;Sessizlik_Adet;Max_Jitter_Ms;Logo;Hata_Detay` |
| `yayin_reklam_log_YYYY-MM-DD.csv` | `Baslangic_Saat;Bitis_Saat;Reklam_Adi;Dosya_Kimligi;Planlanan_Sn;Gercek_Sn;Durum;Drop_Kare;Sessizlik_Sn;Hata_Detay` |
| `grafik_bant_logo_log_YYYY-MM-DD.csv` | `Baslangic_Saat;Bitis_Saat;Sure_Sn;Grafik_Turu;Dosya_Veya_Icerik;Oynayan_Klip;Klip_Dosya_Kimligi;Klip_TC;Tetikleyen;Durum;Hata` |
| `teknik_log_YYYY-MM-DD.csv` | `Tarih_Saat;Seviye;Olay_Turu;Oynayan_Klip;Sure_Sn;Deger;Aciklama` |
| `sistem_log_YYYY-MM-DD.csv` | `Tarih_Saat;Seviye;Bilesen;Cihaz;Kullanici;Olay_Turu;Aciklama` |

---

## 5. Hazır Entegrasyon Kod Örnekleri

### JavaScript / Node.js (`fetch` + WebSocket)
```javascript
const BASE = "http://192.168.100.82:8090";
const API_KEY = process.env.PLAYOUT_WEB_API_KEY;

async function getDailyCommercials(dateStr = "2026-12-09") {
  const res = await fetch(
    `${BASE}/api/v1/reports/daily-commercials?broadcast_date=${dateStr}&channel_code=Semerkand_HD`,
    { headers: { "X-API-Key": API_KEY } }
  );
  if (!res.ok) throw new Error(`HTTP ${res.status}`);
  return await res.json();
}

// Canlı WebSocket dinleyici
const ws = new WebSocket(`ws://192.168.100.82:8090/api/v1/ws/live?api_key=${API_KEY}`);
ws.onmessage = (ev) => {
  const msg = JSON.parse(ev.data);
  if (msg.type === "as_run.logged") console.log("Yeni yayın kaydı:", msg.data);
  if (msg.type === "overlay.logged") console.log("Yeni grafik:", msg.data);
  if (msg.type === "technical.logged") console.warn("Teknik alarm:", msg.data);
};
```

### PHP (cURL)
```php
<?php
function playoutApiGet(string $path): array {
    $ch = curl_init("http://192.168.100.82:8090" . $path);
    curl_setopt_array($ch, [
        CURLOPT_RETURNTRANSFER => true,
        CURLOPT_TIMEOUT => 10,
        CURLOPT_HTTPHEADER => ["X-API-Key: " . getenv("PLAYOUT_WEB_API_KEY")],
    ]);
    $raw = curl_exec($ch);
    curl_close($ch);
    return json_decode($raw, true) ?? [];
}

$overview = playoutApiGet("/api/v1/reports/overview?broadcast_date=" . date("Y-m-d"));
$banners  = playoutApiGet("/api/v1/reports/daily-overlays?broadcast_date=" . date("Y-m-d") . "&overlay_type=BANNER");
```

### C# / ASP.NET Core (`HttpClient`)
```csharp
using var http = new HttpClient { BaseAddress = new Uri("http://192.168.100.82:8090/") };
http.DefaultRequestHeaders.Add("X-API-Key", config["Playout:WebReadApiKey"]);

var json = await http.GetStringAsync($"api/v1/reports/daily-clips?broadcast_date={DateTime.Today:yyyy-MM-dd}&channel_code=Semerkand_HD");
```

### Python (`requests`)
```python
import requests
from datetime import date

r = requests.get(
    "http://192.168.100.82:8090/api/v1/reports/overview",
    params={"broadcast_date": str(date.today()), "channel_code": "Semerkand_HD"},
    headers={"X-API-Key": WEB_READ_API_KEY},
    timeout=10,
)
r.raise_for_status()
data = r.json()
```
