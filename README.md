# Printer Share OneClick

Aplikasi desktop Windows (WPF .NET 10) untuk **1-Click Share Printer** dan **1-Click Fix Error Printer Sharing** pada Windows 10 & Windows 11 (termasuk Windows 11 22H2, 23H2, dan 24H2).

## Fitur Utama

### 1. 1-Click Share Printer (PC Host)
- Deteksi otomatis seluruh printer terpasang beserta Port, Status, Antrean, dan status Share.
- **1-Click Share**: otomatis menyalakan Print Spooler, SMB Server, Network Discovery, mengubah profil jaringan Public ke Private, membuka rule Windows Firewall (`FPS-*` & `NETDIS-*`), dan membagikan printer dengan nama share bersih.
- Menampilkan alamat UNC siap pakai (`\\IP_LAN\NamaShare` dan `\\NAMA_PC\NamaShare`) dengan tombol 1-Click Copy.
- Dilengkapi tombol cepat **Test Print**, **Hapus Antrean Macet**, dan **Stop Share**.

### 2. 1-Click Fix Error Printer Sharing (Host & Client)
Memperbaiki error klasik sharing printer Windows 10/11 dalam satu klik:
- **`0x0000011b`** — Patch `RpcAuthnLevelPrivacyEnabled = 0`
- **`0x00000709`** — Patch `RpcUseNamedPipeProtocol = 1` (RPC over Named Pipes untuk Windows 11 22H2–24H2) + `LegacyDefaultPrinterMode = 1`
- **`0x00000bcb` / `0x00000005`** — Patch Point & Print (`RestrictDriverInstallationToAdministrators = 0`)
- **Windows 11 24H2 SMB Guest & Signing** — `AllowInsecureGuestAuth = 1` & non-strict `RequireSecuritySignature = 0`
- **Password Protected Sharing OFF** (opsional) — Sharing LAN kantor tanpa diminta password berulang
- **Network Profile & Windows Firewall** — Mengubah jaringan Public ke Private & membuka rule File & Printer Sharing + Network Discovery
- **Service & Print Spooler Repair** — Menjalankan otomatis `Spooler`, `LanmanServer`, `LanmanWorkstation`, `FDResPub`, `fdPHost`, `SSDPSRV`, `upnphost` serta membersihkan file antrean macet di `System32\spool\PRINTERS`
- **Backup & Restore Default** — Registry dibackup otomatis sebelum perbaikan dan bisa dikembalikan ke default kapan saja.

### 3. Sambungkan Printer (PC Client)
- Tes konektivitas **Ping & Port 445 (SMB)** ke PC Host.
- **Scan Printer di Host** secara otomatis dan sambungkan hanya dengan **1-Click Sambungkan**.
- Mendukung input kredensial opsional (Username/Password) dan sambung langsung via path UNC (`\\192.168.1.10\NamaPrinter`).

### 4. Auto-Update dari GitHub Releases
- Pengecekan otomatis saat aplikasi dibuka (silent) & tombol manual **Cek Pembaruan**.
- Dual-source rate-limit proof: GitHub Releases API utama + fallback `update.json`.
- Unduh langsung dengan progress bar & restart otomatis mengganti executable portabel.

## Build Lokal

```powershell
dotnet publish src/PrinterShareOneClick/PrinterShareOneClick.csproj `
  -c Release `
  -r win-x64 `
  --self-contained true `
  -p:PublishSingleFile=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -o publish-out
```
