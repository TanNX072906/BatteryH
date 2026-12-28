<p align="center">
  <img src="Assets/logo.png" alt="BatteryH Logo" width="112" height="112" />
</p>

<h1 align="center">BatteryH</h1>

<p align="center">
  <strong>Phần mềm quản lý pin thiết bị ngoại vi Bluetooth &amp; USB Wireless Receiver siêu nhẹ cho Windows 10/11</strong>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/Platform-Windows%2010%20%7C%2011%20(x64)-0078D6?style=flat-square&logo=windows" alt="Windows 10/11" />
  <img src="https://img.shields.io/badge/.NET-8.0%20WPF-512BD4?style=flat-square&logo=dotnet" alt=".NET 8" />
  <img src="https://img.shields.io/badge/License-MIT-34D399?style=flat-square" alt="MIT License" />
</p>

---

## Tính năng chính

- **Hiển thị % pin trực tiếp trên thanh Taskbar (System Tray):**
  - Tự vẽ icon số `%` sắc nét kèm thanh màu trạng thái (*Xanh > 45% • Vàng 21–45% • Đỏ ≤ 20%*), tự động đồng bộ theo giao diện **Dark / Light Mode** của Windows.
  - Mặc định tự động hiện các thiết bị cơ bản đang kết nối (**Tai nghe, Chuột, Bàn phím**).
- **Cửa sổ quản lý toàn bộ thiết bị (Device Manager):**
  - Liệt kê tất cả thiết bị Bluetooth & USB Wireless Receiver với bộ lọc (*Tất cả / Hiển thị trên Taskbar / Đang kết nối*).
  - Bật/tắt hiển thị trên Taskbar riêng cho từng thiết bị chỉ với 1 nút gạt.
- **Tiết kiệm tài nguyên cho chạy ngầm 24/7:**
  - Viết thuần **C# / .NET 8 + WPF + Win32/WinRT** (không dùng Electron hay WebView).
  - Kiến trúc **Event-driven** (`WM_DEVICECHANGE` + chu kỳ quét mặc định 3 phút), giải phóng tài nguyên GDI an toàn, đóng cửa sổ sẽ thu gọn xuống khay hệ thống.
- **Cảnh báo pin yếu, Kiểm tra cập nhật & Tự khởi động:**
  - Thông báo khi pin xuống dưới ngưỡng tùy chỉnh (10%–30%), chỉ báo 1 lần mỗi chu kỳ sạc để tránh spam.
  - Tự kiểm tra phiên bản mới từ GitHub Releases và hiện nút **Cập nhật ngay** (không tự động tải/cài khi chưa bấm).
  - Hỗ trợ bật/tắt **Tự khởi động cùng Windows** ở chế độ ẩn (`--minimized`).

---

## Thiết bị hỗ trợ

| Nhóm thiết bị | Phương thức đọc pin | Trạng thái |
| :--- | :--- | :---: |
| **Bluetooth Classic (HFP)** *(Sony, Edifier, Bose, JBL, Soundcore, G435 BT...)* | Windows PnP `DEVPKEY_Bluetooth_Battery` | ✅ Hỗ trợ đầy đủ |
| **Bluetooth LE (BLE)** *(VXE, ATK, MCHOSE, Attack Shark, M71, AULA, Dareu, E-Dra, Keychron, Akko, Inphic...)* | Windows PnP + BLE GATT Battery Service (`0x180F` / `0x2A19`) | ✅ Hỗ trợ đầy đủ |
| **Chuột 2.4GHz nền tảng CompX / CX52850** *(VXE R1/Mad R, ATK, VGN, MCHOSE, Attack Shark, Zaopin, Darmoshark, Dareu, E-Dra, Ajazz, Delux, Kysona)* | Native Win32 HID CompX 17-byte (`0x08 0x04`) & 65-byte (`0x0D 0xB0`) | ✅ Hỗ trợ đầy đủ |
| **Razer Wireless** *(Viper, DeathAdder, Basilisk, Orochi, Cobra, BlackWidow, DeathStalker...)* | Razer 90-byte HID Feature Report (`0x07 0x80` / `0x84`) | ✅ Hỗ trợ đầy đủ |
| **Logitech USB Receiver** *(Unifying, Logi Bolt, Lightspeed: MX, G304/305, G502, G Pro, G733...)* | Native Win32 HID + **Logitech HID++ 2.0** (`0x1004` / `0x1000` / `0x1001`) | ✅ Hỗ trợ đầy đủ |
| **Logitech G435 LIGHTSPEED (`046D:0ADF`)** | Giao thức Holtek 65-byte CRC-16/XMODEM | ✅ Hỗ trợ đầy đủ |
| **SteelSeries &amp; HyperX Wireless** *(Arctis/Nova, Cloud II Wireless)* | Native Win32 HID vendor battery query | ✅ Hỗ trợ |
| **Tay cầm game (Xbox / Flydigi / GameSir / 8BitDo / DualSense)** | Windows **XInput** (`xinput1_4.dll`) &amp; PlayStation HID | ✅ Hỗ trợ đầy đủ |
| **Đầu thu USB 2.4GHz OEM đóng khác** | Nhận diện thiết bị qua PnP `ContainerId` | ⚠️ Hiện thiết bị (`N/A` nếu hãng khóa giao thức) |

---

## Hướng dẫn cài đặt

Truy cập trang [**Releases**](https://github.com/TanNX072906/BatteryH/releases/latest) để tải phiên bản mới nhất:

### Cách 1: Bộ cài đặt Windows Installer *(Khuyên dùng)*
1. Tải file **`BatteryH-Setup-1.3.2.exe`**.
2. Chạy file cài đặt *(không yêu cầu quyền Administrator, đã tích hợp sẵn .NET 8 Runtime; tự động phát hiện và gỡ phiên bản cũ trước khi cài bản mới mà vẫn giữ nguyên cấu hình thiết bị)*.
3. Tích chọn **Tự khởi động cùng Windows** nếu muốn app chạy tự động khi mở máy.

### Cách 2: Bản Portable (Không cần cài đặt)
1. Tải file **`BatteryH-1.3.2-win-x64-portable.zip`**.
2. Giải nén ra bất kỳ thư mục nào và chạy trực tiếp **`BatteryH.exe`**.

> **Lưu ý Windows SmartScreen:** Vì đây là dự án mã nguồn mở chưa mua chứng chỉ số EV trả phí, lần đầu chạy Windows có thể hiện cảnh báo *Windows protected your PC*. Bạn chỉ cần bấm **More info** → **Run anyway**.

### Ghim icon cạnh Wi-Fi & Volume trên Windows 11
1. Sau khi mở **BatteryH**, bấm vào mũi tên **`^`** ở góc phải thanh Taskbar.
2. Kéo các icon của **BatteryH** ra ngoài thanh Taskbar (hoặc bấm nút **Ghim trên Taskbar** ngay trong cửa sổ app để mở nhanh *Taskbar settings → Other system tray icons*).

---

## Build từ mã nguồn

Yêu cầu: **Windows 10 (19041+) / Windows 11**, **.NET 8 SDK** *(tùy chọn: **Inno Setup 6** nếu muốn đóng gói installer)*.

```powershell
# Clone repository
git clone https://github.com/TanNX072906/BatteryH.git
cd BatteryH

# Build bản Release
dotnet build -c Release

# Hoặc đóng gói cả Portable ZIP + Windows Installer (.exe)
.\scripts\build-release.ps1
```

---

## Cấu hình & Dữ liệu

- File cấu hình được lưu gọn nhẹ tại: `%AppData%\BatteryH\settings.json`
- Khởi chạy ở chế độ ẩn xuống Taskbar: `BatteryH.exe --minimized`
- Chế độ chẩn đoán nhanh thiết bị (xuất ra `%AppData%\BatteryH\diag.txt`): `BatteryH.exe --diag`

---

## Giấy phép

Phát hành theo giấy phép [MIT License](LICENSE).
