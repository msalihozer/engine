# Broadcast TV Playout & Ingest Video Engine (1080i50 MXF OP1a)

7/24 profesyonel TV yayın sistemleri için **C++20 Windows Service** tabanlı Playout, Live SDI Pass-through ve MXF Ingest motoru ile **C# (.NET 8) WPF** masaüstü MCR kontrol uygulaması.

## Dell EMC Windows Server Kurulumu (Sadece Motor)

Doğrudan kurulum paketini indirip Dell EMC sunucuda Yönetici olarak çalıştırın:
- **[dist/BroadcastEngineSetup.exe](dist/BroadcastEngineSetup.exe)** *(AJA NTV2 SDK 18.0 + Windows Server 2016/2019/2022 uyumlu FFmpeg 7.1.1 dahili)*

```powershell
# Dell EMC sunucuda kurulum sonrası doğrulama
Get-Service BroadcastEngineService
Get-Content "C:\Program Files\BroadcastEngine\logs\broadcast_engine_*.log" -Tail 30
```

## Temel Özellikler
- **Yayın Standardı:** 1080i50 (1920×1080, 25 fps TFF, Rec.709, 48 kHz 24-bit 8/16 kanal PCM)
- **Medya Formatı:** MXF OP1a XDCAM HD422 (50 Mbps CBR, Closed GOP) okuma & yazma
- **Donanım Desteği:** AJA NTV2 SDK (`Corvid44/88`, `Kona 4/5`), Blackmagic DeckLink SDK, Virtual SDI (test)
- **Kesintisiz Geçiş (Gapless):** Çift decoder slotu + lock-free SPSC ring buffer + ön-tahsisli frame havuzu
- **Dayanıklılık:** Windows Service + 3 sn otomatik crash recovery + donanımsal E-E SDI Bypass Routing + atomik playlist durum kaydı
- **Uzak MCR Kontrolü:** TCP JSON-RPC (`9550`) + canlı ağ önizleme (`MJPEG`) + `D:\Clips` arka plan indeksleyici

## Derleme
```powershell
# C++20 Motor (AJA destekli) + Testler + Dell EMC Kurulum EXE
.\scripts\build-installer.ps1

# Tam çözüm (Motor + Testler + WPF Kontrol Arayüzü)
.\scripts\build.ps1 -EnableAja -RunTests
```
