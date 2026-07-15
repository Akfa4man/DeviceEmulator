# DeviceEmulator UdeCx driver

`DeviceEmulatorUde` — KMDF-клиент системной USB Device Emulation class extension (`UdeCx.sys`). Драйвер создаёт виртуальный host controller и подключаемое из WPF-приложения vendor-specific USB 2.0 устройство.

## Поток данных

1. Приложение отправляет `IOCTL_DEVICE_EMULATOR_UDE_PLUG_IN` с VID/PID.
2. Драйвер создаёт device/configuration descriptors, endpoint 0 и bulk endpoints `0x01`/`0x81`, затем вызывает `UdecxUsbDevicePlugIn`.
3. Bulk OUT URB попадает в очередь запросов драйвера и извлекается приложением через `IOCTL_DEVICE_EMULATOR_UDE_READ_REQUEST`.
4. Приложение отправляет найденный ответ через `IOCTL_DEVICE_EMULATOR_UDE_WRITE_RESPONSE`.
5. Драйвер завершает ожидающий bulk IN URB либо сохраняет ответ до его появления.
6. `IOCTL_DEVICE_EMULATOR_UDE_PLUG_OUT` вызывает `UdecxUsbDevicePlugOutAndDelete`.

Контракт IOCTL находится в `public.h`; управляемые значения должны оставаться синхронизированными с константами в `Connections/UdeDeviceConnection.cs`.

## Сборка и тестовая установка

Запускайте сборку через 64-битный MSBuild, потому что WDK 28000 для Visual Studio 2026 поставляется как x64-комплект:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Build-Driver.ps1 -Configuration Debug
```

Для локальной тестовой установки откройте PowerShell от имени администратора:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install-Driver.ps1 -TrustTestCertificate
```

Тестовая подпись предназначена только для разработки. Если Windows не загружает драйвер, потребуется включить `TESTSIGNING` и перезагрузить компьютер.

## Ограничения

- один подключённый виртуальный USB device на экземпляр контроллера;
- до 16 ожидающих OUT-пакетов и ответов;
- до 4096 байт в одном сообщении;
- только x64-конфигурация проекта;
- WinUSB INF из комплекта автоматически подходит только для `VID_CAFE&PID_4001`.

Перед production-использованием назначьте собственные VID/PID, замените тестовый INF, подпишите драйверный пакет и прогоните Driver Verifier/HLK на отдельной тестовой системе.
