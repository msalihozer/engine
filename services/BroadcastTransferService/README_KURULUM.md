# Adım 3 Kurulum Rehberi — BroadcastTransferService (`192.168.3.202`)

`BroadcastTransferService`, `192.168.3.202` Windows sunucusunda 7/24 çalışan, kendi .NET 8 çalışma zamanını içinde barındıran (**ek kurulum gerektirmez**) güvenli dosya transfer ve doğrulama servisidir.

## Ne Yapar?
- **3 Kademeli Kaynak Çözümü:**
  1. `LIBEROMAMSK` (`192.168.3.254`) üzerinden `\\192.168.3.70\tv_mam\HighRes\...`
  2. Yayın manifest yolu — `10.34.203.254` otomatik olarak **`192.168.3.254`** (`\\192.168.3.254\tv_yayin_arsiv\...`) olarak çevrilir!
  3. Yedek MAM depolamaları (`storageId 5, 6`)
- **Atomik & Çökme Korumalı Kopyalama:** Önce `<klip>.mxf.transfer.part` olarak kopyalar (maks. 2 eşzamanlı transfer + `60 MB/s` hız sınırı ile `206` diskini boğmaz), her 4 sn'de `lease` uzatır, kopya sonunda **boyut + Head/Mid/Tail SHA-256** doğrular, atomik olarak `.mxf` adına çevirir ve `206:9550` üzerinden FFmpeg `clips.probe_file` ile onaylatır.
- **ON-AIR & Disk Koruması:** `206`'da o an yayında (`ON_AIR`) veya sırada (`CUED`) olan dosyanın üzerine asla yazmaz (`60 sn` erteler); `D:` boş alanı `< 50 GB` ise transferi durdurup `CRITICAL` alarm üretir.
- **7/24 Cihaz İzleme:** Her 10 saniyede hem kendi (`transfer-202`) hem de `206` (`playout-206-master`) durumunu `192.168.100.82:8090` Orchestrator'a bildirir (Web Portal'da her iki cihaz da anlık `ONLINE` görünür).

---

## Adım Adım Kurulum (`192.168.3.202`)

1. GitHub Release'ten **`BroadcastTransferService-win-x64.zip`** paketini indirin ve örneğin `C:\Temp\BroadcastTransferService` klasörüne açın.
2. **PowerShell'i Yönetici olarak** açıp kurulumu çalıştırın:
   ```powershell
   cd C:\Temp\BroadcastTransferService
   powershell -ExecutionPolicy Bypass -File .\install-service.ps1
   ```
3. Ayar dosyasını açıp **`192.168.100.82`'de ürettiğiniz `TRANSFER_API_KEY`** değerini girin:
   ```powershell
   notepad "C:\Program Files\BroadcastTransferService\appsettings.json"
   ```
   - `TransferApiKey`: `xfr_...` (Adım 1'de üretilen anahtar)
   - `TargetShareOverrides.playout-206-master`: Boş bırakırsanız otomatik olarak önce `\\192.168.3.206\ClipsSemTV`, yoksa `\\192.168.3.206\Clips` yolunu bulur; net belirtmek isterseniz `"\\\\192.168.3.206\\Clips"` yazabilirsiniz.
4. **SMB Paylaşım Yetkisi (ÇOK ÖNEMLİ!):**
   Windows servisleri varsayılan olarak `LocalSystem` ile çalışır ve ağ paylaşımlarına (`\\192.168.3.70`, `\\192.168.3.254`, `\\192.168.3.206`, `\\172.30.6.70`) erişemez!
   - `services.msc` açın → **Semerkand Broadcast Transfer Service** → **Özellikler** → **Oturum Açma (Log On)** sekmesi → **Bu hesap** diyerek ağ paylaşımlarına erişebilen Windows kullanıcısını ve şifresini girin → **Tamam**.
5. Servisi başlatın ve logu izleyin:
   ```powershell
   Start-Service BroadcastTransferService
   Get-Content "C:\ProgramData\BroadcastTransferService\logs\transfer_$(Get-Date -Format yyyy-MM-dd).log" -Wait -Tail 30
   ```
6. **Doğrulama (`192.168.100.82` üzerinden veya tarayıcıdan):**
   10 saniye içinde `http://192.168.100.82:8090/api/v1/devices` yanıtında hem `transfer-202` hem de `playout-206-master` **`"status": "ONLINE"`** görünmelidir!
