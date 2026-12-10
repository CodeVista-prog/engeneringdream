# TouchBridge

TouchBridge is a Windows desktop app that lets a touchscreen control a Windows 11 PC and Autodesk Fusion. The same app runs in controller mode on the HP laptop and receiver mode on the PC being controlled.

The interface is intentionally reduced to one premium dark trackpad surface. Connection setup, gesture modes and advanced controls are available in compact overlays so the trackpad remains the primary experience.

## Build and start

Build with the .NET 11 SDK on Windows:

```powershell
dotnet restore .\TouchBridge.csproj --configfile .\NuGet.Config
dotnet run --project .\TouchBridge.csproj
```

For a standalone Windows x64 executable:

```powershell
dotnet publish .\TouchBridge.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

Developer builds are unsigned and may be blocked by Smart App Control if Microsoft does not recognize them. With Smart App Control enabled, Microsoft says apps must be recognized by its app-intelligence service or signed with a certificate from a CA in the Microsoft Trusted Root Program. This repository does not include a signing certificate. Check **Windows Security > App & browser control > Smart App Control** for the setting and its available options.

Run the published app on both Windows PCs. They must be on the same private network. On the PC to control, choose **Empfangen**; the receiver starts automatically and shows its private IP and six-digit code. Use **Daten kopieren** to copy them. On the HP laptop, paste or enter the code and enter the receiver's IP; the last used IP is remembered. Choose **Verbinden** and compare the certificate fingerprint with the one displayed in the receiver's **Bedienfeld**. The target PC asks for approval before accepting each connection. Windows Firewall may ask you to allow TouchBridge on private networks.

## USB cable

A normal passive USB-A-to-C cable does not provide Ethernet and will not connect either PC by itself. Use Windows USB-Ethernet/RNDIS tethering, a USB network adapter, or a purpose-built USB link cable that exposes a network adapter. On both PCs, enable the USB network adapter and allow it on the private network.

On the controller PC, choose **USB suchen**. TouchBridge detects USB/RNDIS/tethering adapters and probes the direct-link subnet for a running receiver. It then fills the target IP; enter or paste the six-digit code and choose **Verbinden**. Standard private-network pairing and certificate approval remain active.

Wi-Fi works as well: connect both PCs to the same Wi-Fi network, switch the receiver to **Empfangen**, and click **WLAN-Daten** to copy that PC's Wi-Fi IP together with its pairing code. Paste the data on the controller and click **Verbinden**. If Windows Firewall prompts, allow TouchBridge on private networks.

If connection fails, confirm that the receiver button shows **Empfänger stoppen**, accept the certificate check on the controller and the incoming-connection prompt on the receiver, and allow TouchBridge through Windows Firewall on private networks on the receiver PC. Guest Wi-Fi and router/client isolation can block traffic between otherwise connected devices.

## Controls

- The main window is a glassy, dark Apple-inspired trackpad surface with a compact title bar and connection dock. Open **Bedienfeld** on the touch surface for screen preview, shortcuts, system actions, text entry, and sensitivity settings.
- The trackpad also supports a physical mouse: move to control the pointer, left-drag to drag, right-click to right-click, and use the mouse wheel to scroll.
- **Windows mode:** one finger moves the pointer; tap clicks; two-finger movement scrolls; two-finger tap right-clicks.
- **Fusion mode:** one-finger drag orbits; two-finger drag pans; pinch zooms; tap clicks.
- **Live screen:** the controller shows a downscaled desktop preview and accepts direct touch, click, and drag on the image. Two-finger movement scrolls.
- The receiver's **Bildschirm übertragen** checkbox is off by default and resets after each session. The receiver can also turn it off during a session.
- Pointer and scrolling speed are adjustable. The drag-lock button holds the left mouse button while moving on the touchpad.
- The buttons provide Windows 11 system shortcuts, virtual-desktop switching, navigation keys, copy/paste, volume controls, and text entry.
- Additional quick controls include middle-click, volume and brightness adjustment, window snapping, and switching or creating virtual desktops through Windows shortcuts.
- The quick-control panel also provides expanded navigation keys, media controls, display keys, common app launchers, and PC lock/sleep/power actions.
- Window controls, monitor shortcuts, desktop shortcuts, and additional app/file launch actions are available in the quick-control panel.
- Custom app launch commands are limited to a vetted allowlist for safer remote execution.
- Control input and preview use the same TLS-protected connection. The receiver accepts private-network addresses only, requires a fresh pairing code and visible approval, and is not a background service.

Windows prevents TouchBridge from controlling elevated windows when the receiver is not elevated. Screen preview is JPEG-based and optimized for interaction, not high-frame-rate video.
