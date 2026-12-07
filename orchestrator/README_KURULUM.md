# Adım 1 Kurulum Rehberi — Merkezi DB + Orchestrator API (`192.168.100.82`)

Bu paket `192.168.100.82` Docker sunucusu üzerinde **PostgreSQL 16** veritabanını ve **FastAPI Orchestrator (Port 8090)** servisini kurar.

## Mimari & Güvenlik Özeti
- **PostgreSQL 16 (`broadcast_ops_db`):** Dış ağa (`0.0.0.0`) KAPALIDIR. Sadece Docker iç ağından (`broadcast_ops_net`) ve sunucu içinden `127.0.0.1:5432` üzerinden erişilebilir.
- **Orchestrator API (`broadcast_ops_api`):** `8090` portundan REST + WebSocket (`/api/v1/ws/live`) hizmeti verir. Non-root (`appuser`) kullanıcıyla çalışır.
- **Rol Bazlı API Anahtarları:**
  - `ADMIN_API_KEY`: Tam yetki (cihaz ekleme, yedek `207` tanımı vb.)
  - `CONTROLLER_API_KEY`: MCR Controller (liste yükleme, As-Run, transfer tetikleme/iptal/tekrar)
  - `TRANSFER_API_KEY`: `192.168.3.202` Transfer Servisi (kuyruktan iş alma, ilerleme/doğrulama bildirme)
  - `WEB_READ_API_KEY`: Web Portal (sadece salt-okunur izleme + canlı WebSocket)
- **5 Saniyelik Watchdog:** Transfer servisi çöker veya ağ koparsa `30 sn` içinde `lease` süresi dolan işleri otomatik kurtarır ve tekrar kuyruğa alır; `25 sn` heartbeat göndermeyen cihazı `OFFLINE` işaretler.

---

## Adım Adım Kurulum (`192.168.100.82` SSH)

### 1. Dosyaları Sunucuya Alın
```bash
sudo mkdir -p /opt/broadcast-orchestrator
sudo chown "$USER:$USER" /opt/broadcast-orchestrator
cd /opt/broadcast-orchestrator

# Repo'yu çekip sadece orchestrator klasörünü alın (veya git clone)
git clone --depth 1 https://github.com/msalihozer/engine.git /tmp/engine-repo
cp -r /tmp/engine-repo/orchestrator/* /tmp/engine-repo/orchestrator/.env.example /opt/broadcast-orchestrator/
rm -rf /tmp/engine-repo
```

> **Not:** `192.168.100.82` sunucusunda internete/GitHub'a erişim yoksa `orchestrator/` klasörünü SCP/WinSCP ile doğrudan `/opt/broadcast-orchestrator/` içine kopyalayabilirsiniz.

### 2. Güçlü Şifre ve API Anahtarlarını Üretin
```bash
cd /opt/broadcast-orchestrator
chmod +x generate-env.sh backup-db.sh
./generate-env.sh
```
Ekranda yazdırılan 4 API anahtarını (`ADMIN_API_KEY`, `CONTROLLER_API_KEY`, `TRANSFER_API_KEY`, `WEB_READ_API_KEY`) güvenli bir yere not alın. Sonraki adımlarda `202` servisi, Controller ve Web Portal ayarlarına bu anahtarlar girilecektir.

### 3. Docker Konteynerlerini Başlatın
```bash
cd /opt/broadcast-orchestrator
docker compose up -d --build
```

Konteynerlerin sağlıklı (`healthy`) olduğunu kontrol edin:
```bash
docker compose ps
docker compose logs -f --tail=40 api
```
*(Log takibinden çıkmak için `Ctrl+C`.)*

### 4. Firewall Ayarı (Gerekliyse)
`8090` portuna sadece yayın ağı (MCR Controller, `192.168.3.202`, Web sunucusu) erişebilecek şekilde izin verin.

**UFW (Ubuntu/Debian):**
```bash
sudo ufw allow from 192.168.3.0/24 to any port 8090 proto tcp
sudo ufw allow from 172.30.0.0/16 to any port 8090 proto tcp
# Web portalınız farklı VLAN'daysa onun IP'sini de ekleyin:
# sudo ufw allow from <WEB_SERVER_IP> to any port 8090 proto tcp
```

**firewalld (RHEL/Rocky/CentOS):**
```bash
sudo firewall-cmd --permanent --add-rich-rule='rule family="ipv4" source address="192.168.3.0/24" port protocol="tcp" port="8090" accept'
sudo firewall-cmd --permanent --add-rich-rule='rule family="ipv4" source address="172.30.0.0/16" port protocol="tcp" port="8090" accept'
sudo firewall-cmd --reload
```

### 5. Kurulum Doğrulama Testleri (`curl`)
```bash
# 1) Sağlık kontrolü (API + PostgreSQL)
curl -s http://127.0.0.1:8090/api/v1/health
# Beklenen: {"status":"ok","db":"ok","ws_clients":0,"server_time":"..."}

# 2) Yetkisiz erişim engeli testi (401 dönmeli!)
curl -i http://127.0.0.1:8090/api/v1/devices

# 3) Kayıtlı cihazları (206 ve 202) listeleme testi
source /opt/broadcast-orchestrator/.env
curl -s -H "X-API-Key: ${WEB_READ_API_KEY}" http://127.0.0.1:8090/api/v1/devices | python3 -m json.tool

# 4) Web Portal Özet Ekranı testi
curl -s -H "X-API-Key: ${WEB_READ_API_KEY}" http://127.0.0.1:8090/api/v1/health/overview | python3 -m json.tool
```

Ayrıca tarayıcıdan API dokümantasyonunu (Swagger) görebilirsiniz:
`http://192.168.100.82:8090/docs`

### 6. Günlük Otomatik Veritabanı Yedeği (Önerilen)
```bash
crontab -e
```
Şu satırı ekleyin (her gece 04:15'te sıkıştırılmış yedek alır, 14 günden eskileri temizler):
```cron
15 4 * * * /opt/broadcast-orchestrator/backup-db.sh >> /var/log/broadcast-db-backup.log 2>&1
```

---

## İleride Yedek Playout (`192.168.3.207`) Ekleme
Yedekli sisteme geçildiğinde tek bir API çağrısıyla `207` sisteme eklenir, transfer kuyruğu otomatik olarak hem `206` hem `207` için iş üretir:
```bash
source /opt/broadcast-orchestrator/.env
curl -X POST http://127.0.0.1:8090/api/v1/devices \
  -H "X-API-Key: ${ADMIN_API_KEY}" \
  -H "Content-Type: application/json" \
  -d '{
    "device_id": "playout-207-backup",
    "display_name": "Playout Backup (207)",
    "device_type": "ENGINE",
    "role": "BACKUP",
    "channel_code": "Semerkand_HD",
    "ip_address": "192.168.3.207",
    "control_port": 9550,
    "target_clips_unc": "\\\\192.168.3.207\\ClipsSemTV-BackUp",
    "sdi_channel": 1,
    "active": true
  }'
```
