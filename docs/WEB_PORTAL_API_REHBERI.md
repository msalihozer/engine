# Semerkand-TV Playout v2.0 — Web Sitesi & Log Entegrasyon Rehberi

Bu rehber, mevcut web sitenizin **`192.168.100.82:8090`** merkezi PostgreSQL + FastAPI sunucusu ve **`\\172.30.6.70\tv_it\Sem-Otomasyon-Log\`** günlük log dosyalarıyla haberleşmesi için tüm uç noktaları özetler.

---

## 1. Kimlik Doğrulama (Header)
Tüm `GET` rapor ve izleme isteklerinde şu HTTP başlığı gönderilir:
```http
X-API-Key: <WEB_READ_API_KEY>
```
*(Kullanıcı ekleme/düzenleme işlemleri için `ADMIN_API_KEY` kullanılır.)*

---

## 2. Hazır Rapor ve İzleme API Uç Noktaları (`http://192.168.100.82:8090`)

| Amaç | HTTP Uç Noktası | Dönen Veriler |
|---|---|---|
| **Canlı Genel Özet (Dashboard)** | `GET /api/v1/reports/overview?broadcast_date=2026-12-09&channel_code=Semerkand_HD` | Tüm cihazlar (`206`, `202`, Controller'lar), yayın/reklam adet ve süreleri, grafik sayıları, teknik/sistem alarm sayıları, transfer durumları |
| **Günlük Klip Logları** | `GET /api/v1/reports/daily-clips?broadcast_date=2026-12-09&channel_code=Semerkand_HD` | Klip bazlı: **kaç defa oynadı**, **toplam süre**, yarım kalan (`SKIPPED_EARLY`), drop, sessizlik, jitter + kronolojik tam oynama listesi |
| **Günlük Reklam Raporu (Proof-of-Play)** | `GET /api/v1/reports/daily-commercials?broadcast_date=2026-12-09&channel_code=Semerkand_HD` | Reklam bazlı: **hangi saat:dk:sn girdi (`air_times`)**, **günde kaç defa**, **toplam gösterim süresi**, atlanan/eksik/hatalı reklamlar |
| **Bant Reklam / Logo / Saat / İmsakiye / Altyazı** | `GET /api/v1/reports/daily-overlays?broadcast_date=2026-12-09&channel_code=Semerkand_HD&overlay_type=BANNER` | `overlay_type` = `BANNER`, `LOGO`, `CLOCK`, `IMSAKIYE`, `SUBTITLE` (boş bırakılırsa hepsi). **Saat:dk:sn**, **kaç defa girdi**, **hangi klip oynarken girdi (`during_clips`)**, toplam süre, hata sayısı |
| **Teknik Loglar** | `GET /api/v1/reports/daily-technical?broadcast_date=2026-12-09&channel_code=Semerkand_HD` | `FRAME_DROP`, `AUDIO_SILENCE` (sessizlik), `SYNC_JITTER` (kayma), `GENLOCK_UNLOCK`, `SDI_INPUT_LOST`, `BYPASS_RELAY`, `DISK_LOW`, `CPU_HIGH` |
| **Sistem & Controller Logları** | `GET /api/v1/reports/daily-system?broadcast_date=2026-12-09` | Cihaz bağlantı/kesinti, Controller sağlık kontrolleri, servis başlangıç ve hataları (`?component=CONTROLLER` filtrelenebilir) |
| **Cihazlar & Sistem Bilgisi** | `GET /api/v1/devices` | `206`, `202`, Controller'ların anlık CPU, RAM, disk, genlock, aktif klip ve çevrimiçi durumu |
| **Günlük Yayın Listeleri** | `GET /api/v1/playlists/current?broadcast_date=2026-12-09&channel_code=Semerkand_HD` | Versiyonlu günlük akış ve satır bazlı dosya/yayın durumları |
| **Transfer Kuyruğu** | `GET /api/v1/transfers?channel_code=Semerkand_HD&limit=200` | Aktif/bekleyen/tamamlanan/hatalı dosya transferleri |
| **Kullanıcılar** | `GET /api/v1/users` / `POST /api/v1/users` / `PATCH /api/v1/users/{id}` | Web portalı ve MCR operatör kullanıcı yönetimi |
| **Canlı WebSocket Akışı** | `ws://192.168.100.82:8090/ws/live?api_key=<WEB_READ_API_KEY>` | Anlık `as_run.logged`, `overlay.logged`, `technical.logged`, `transfer.updated`, `device.updated` olayları |

---

## 3. Fiziksel Ayrıştırılmış Günlük Log Dosyaları (`\\172.30.6.70\tv_it\Sem-Otomasyon-Log\`)

Her gün otomatik olarak `YYYY-MM-DD\Semerkand_HD\` klasörü altında **5 ayrı UTF-8 BOM CSV** (`;` ayraçlı, Excel uyumlu) dosyası oluşur:
- `yayin_klip_log_YYYY-MM-DD.csv` — Program/Klip/Canlı yayın akış kayıtları (süre, tamamlanma/atlanma, drop, sessizlik, jitter)
- `yayin_reklam_log_YYYY-MM-DD.csv` — Yalnızca Reklam Proof-of-Play kayıtları
- `grafik_bant_logo_log_YYYY-MM-DD.csv` — Bant Reklam, Logo, Saat, İmsakiye, Altyazı (saat:dk:sn + hangi klip oynarken girdi)
- `teknik_log_YYYY-MM-DD.csv` — Drop, sessizlik, kayma/jitter, genlock/SDI/disk/CPU alarmları
- `sistem_log_YYYY-MM-DD.csv` — Servis, cihaz, bağlantı ve sistem olayları
