# Offline P2P Share — GUI edition

Cross-platform C# desktop GUI for Windows and macOS, targeting **.NET 10**.

## Features
- Interactive Avalonia desktop UI
- TCP file transfer on port 5000
- UDP peer discovery on port 5001
- Incoming-file accept/reject dialog
- 8 MiB transfer buffer
- SHA-256 verification before received files are finalized
- Progress percentage and speed
- Preserves the supplied `FILE_V1`, `ACCEPT`, `REJECT`, `VERIFIED`, and `FAILED` transfer protocol
- Internet is not required when both computers have a reachable local IP network (Wi-Fi, hotspot, Ethernet, or supported Bluetooth PAN)

## Requirements
- .NET 10 SDK on both devices
- Both devices on a reachable local network
- Allow inbound TCP 5000 and UDP 5001 through the firewall

## Run
```bash
dotnet restore
dotnet run
```

Keep the application open on the receiving computer. On the sender, select the receiver in Nearby devices or enter its IP, choose a file, and click Send file. Incoming requests show an accept/reject dialog.

## Notes
- This project uses TCP/IP for file data; it does not implement direct Bluetooth-radio transfer.
- UDP broadcast discovery may be blocked by hotspots, guest networks, or firewall rules. Enter the receiver IP manually if discovery fails.
- The project has not been compiled in this environment. If package restore fails, check NuGet connectivity and your installed .NET 10 SDK using `dotnet --list-sdks`.
