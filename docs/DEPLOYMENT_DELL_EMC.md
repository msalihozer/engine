# Dell EMC Windows Server Kurulum & Donanım SDK Kılavuzu

Bu kılavuz, **Broadcast TV Playout & Ingest Video Engine** sistemini hem geliştirme ortamında hem de fiziksel **AJA / Blackmagic** SDI kartlı **Dell EMC Windows Server** üretim sunucusunda devreye alma adımlarını içerir.

---

## 1. Hızlı Geliştirme / Test Başlangıcı (Kart Gerektirmeden)

Bu makinede `VirtualSDI` backend'i ile gerçek 1080i50 MXF OP1a klipleri oynatabilir ve MXF kayıt alabilirsiniz:

```powershell
# 1. Örnek 1080i50 XDCAM HD422 50Mbps MXF klipleri üret (test_clips klasörüne)
.\scripts\generate-sample-mxf.ps1

# 2. C++20 Motoru + Testleri + C# WPF Masaüstü Arayüzünü derle
.\scripts\build.ps1 -RunTests

# 3. Motoru (konsol) ve WPF Kontrol Arayüzünü birlikte başlat
.\scripts\run-dev.ps1
```

---

## 2. Dell EMC Windows Server'da Fiziksel AJA Kartı (NTV2 SDK) ile Derleme

1. Dell EMC sunucuda **AJA Retail / NTV2 Windows sürücüsünü** kurun ve AJA Control Panel üzerinden kartın göründüğünü doğrulayın.
2. Açık kaynak AJA NTV2 SDK'sını (`libajantv2`) `third_party/libajantv2` klasörüne klonlayın:
   ```powershell
   git clone --depth 1 --branch ntv2_18_0_0 https://github.com/aja-video/libajantv2.git third_party\libajantv2
   ```
3. AJA desteği açık olacak şekilde derleyin:
   ```powershell
   .\scripts\build.ps1 -EnableAja
   ```
4. `config\engine.default.json` dosyasında donanım ve dizin ayarlarını düzenleyin:
   ```json
   "engine": {
     "clips_directory": "D:\\Clips",
     "recordings_directory": "D:\\Recordings"
   },
   "hardware": {
     "backend": "aja",
     "device_index": 0,
     "sdi_output_channel": 1,
     "sdi_input_channel": 2,
     "reference_source": "external",
     "bypass_relay_on_shutdown": true
   }
   ```

---

## 3. Blackmagic DeckLink Kartı ile Derleme (Opsiyonel)

1. Blackmagic Desktop Video sürücüsünü ve **DeckLink SDK**'yı indirin.
2. Windows SDK içindeki `DeckLinkAPI_h.h` ve `DeckLinkAPI_i.c` başlıklarını `third_party\decklink\` içine koyun.
3. `.\scripts\build.ps1 -EnableDeckLink` ile derleyin ve `config\engine.default.json` içinde `"backend": "decklink"` seçin.

---

## 4. 7/24 Windows Service Olarak Kurulum (Dell EMC Sunucu)

Yönetici (Administrator) PowerShell penceresinde:

```powershell
.\scripts\install-service.ps1
Start-Service BroadcastEngineService
Get-Service BroadcastEngineService
```

- Servis çökerse Windows SCM tarafından **3 saniye içinde otomatik yeniden başlatılır** ve `state\playlist_state.json` dosyasından yayın akışını toparlar.
- `BroadcastControlUI.exe` uygulamasını ister doğrudan Dell EMC sunucuda, ister ağdaki bir **MCR operatör bilgisayarında** çalıştırıp sunucu IP'si ve port `9550` üzerinden bağlanabilirsiniz (`engine.default.json` → `"bind_address": "0.0.0.0"`).
- Arayüz kapansa dahi **yayın kesilmez**.
