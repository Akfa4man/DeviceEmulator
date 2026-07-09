# DeviceEmulator

WPF-приложение на C# для эмуляции ответов устройств по TCP, UDP, COM и USB-serial.

## Запуск

```powershell
dotnet run --project .\DeviceEmulator.csproj
```

## Форматы портов

- TCP/UDP вход: `5000` или `127.0.0.1:5000`
- TCP/UDP отдельный ответ: `127.0.0.1:6000`
- COM/USB: `COM3` или `COM3:9600`

USB реализован как USB-serial режим: устройство должно отображаться в Windows как последовательный порт.

## Данные приложения

Конфигурации соединений сохраняются в `%LOCALAPPDATA%\DeviceEmulator\devices.json`.

Логи каждой сессии создаются в отдельной папке `%LOCALAPPDATA%\DeviceEmulator\Logs\yyyy-MM-dd_HH-mm-ss`:

- `all.log`
- `program_errors.log`
- `connection_errors.log`
- `program_info.log`
- `connection_info.log`
