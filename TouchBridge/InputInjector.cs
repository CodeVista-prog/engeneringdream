using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace TouchBridge;

internal static class RemoteInputInjector
{
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;
    private const uint MouseMove = 0x0001;
    private const uint MouseVerticalWheel = 0x0800;
    private const uint MouseHorizontalWheel = 0x1000;
    private const uint MouseAbsolute = 0x8000;
    private const uint MouseVirtualDesk = 0x4000;
    private const uint MouseLeftDown = 0x0002;
    private const uint MouseLeftUp = 0x0004;
    private const uint MouseRightDown = 0x0008;
    private const uint MouseRightUp = 0x0010;
    private const uint MouseMiddleDown = 0x0020;
    private const uint MouseMiddleUp = 0x0040;
    private const uint KeyUp = 0x0002;
    private const uint KeyUnicode = 0x0004;
    private static readonly HashSet<int> PressedKeys = [];
    private static readonly HashSet<string> PressedButtons = [];
    private static readonly object InputStateLock = new();

    public static bool TryExecute(JsonElement message, out string? error)
    {
        error = null;
        if (message.ValueKind != JsonValueKind.Object ||
            !message.TryGetProperty("type", out JsonElement typeElement) ||
            typeElement.ValueKind != JsonValueKind.String)
        {
            error = "Befehlstyp fehlt.";
            return false;
        }

        switch (typeElement.GetString())
        {
            case "move":
                if (!TryGetInt(message, "dx", -500, 500, out int dx) ||
                    !TryGetInt(message, "dy", -500, 500, out int dy))
                {
                    error = "Ungültige Mausbewegung.";
                    return false;
                }

                SendMouse(dx, dy, 0, MouseMove);
                return true;

            case "move-absolute":
                if (!TryGetInt(message, "x", 0, 65535, out int x) ||
                    !TryGetInt(message, "y", 0, 65535, out int y))
                {
                    error = "Ungültige absolute Mausposition.";
                    return false;
                }

                SendMouse(x, y, 0, MouseMove | MouseAbsolute | MouseVirtualDesk);
                return true;

            case "wheel":
                if (!TryGetInt(message, "dx", -240, 240, out int wheelX) ||
                    !TryGetInt(message, "dy", -240, 240, out int wheelY))
                {
                    error = "Ungültiges Scrollrad-Ereignis.";
                    return false;
                }

                if (wheelX != 0)
                {
                    SendMouse(0, 0, wheelX, MouseHorizontalWheel);
                }

                if (wheelY != 0)
                {
                    SendMouse(0, 0, wheelY, MouseVerticalWheel);
                }

                return true;

            case "button":
                if (!message.TryGetProperty("button", out JsonElement buttonElement) ||
                    buttonElement.ValueKind != JsonValueKind.String ||
                    !message.TryGetProperty("down", out JsonElement downElement) ||
                    downElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    error = "Ungültiger Maustastenbefehl.";
                    return false;
                }

                return SetButton(buttonElement.GetString()!, downElement.GetBoolean(), out error);

            case "key":
                if (!TryGetInt(message, "key", 1, 255, out int key) ||
                    !message.TryGetProperty("down", out JsonElement keyDown) ||
                    keyDown.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    error = "Ungültiger Tastaturbefehl.";
                    return false;
                }

                return SetKey(key, keyDown.GetBoolean(), out error);

            case "text":
                if (!message.TryGetProperty("text", out JsonElement textElement) ||
                    textElement.ValueKind != JsonValueKind.String ||
                    (textElement.GetString()?.Length ?? 0) > 512)
                {
                    error = "Ungültiger Text (maximal 512 Zeichen).";
                    return false;
                }

                SendText(textElement.GetString() ?? string.Empty);
                return true;

            case "release":
                ReleaseAll();
                return true;

            case "launch":
                if (!message.TryGetProperty("app", out JsonElement appElement) ||
                    appElement.ValueKind != JsonValueKind.String)
                {
                    error = "Ungültiges Programm.";
                    return false;
                }

                return TryLaunch(appElement.GetString(), out error);

            case "custom-launch":
                if (!message.TryGetProperty("command", out JsonElement commandElement) ||
                    commandElement.ValueKind != JsonValueKind.String)
                {
                    error = "Ungültiger Startbefehl.";
                    return false;
                }

                return TryCustomLaunch(commandElement.GetString(), out error);

            case "window":
                if (!message.TryGetProperty("action", out JsonElement windowAction) ||
                    windowAction.ValueKind != JsonValueKind.String)
                {
                    error = "Ungültige Fensteraktion.";
                    return false;
                }

                return TryWindowAction(windowAction.GetString(), out error);

            case "system":
                if (!message.TryGetProperty("action", out JsonElement systemAction) ||
                    systemAction.ValueKind != JsonValueKind.String)
                {
                    error = "Ungültige PC-Aktion.";
                    return false;
                }

                return TrySystemAction(systemAction.GetString(), out error);

            default:
                error = "Nicht unterstützter Befehl.";
                return false;
        }
    }

    public static void ReleaseAll()
    {
        lock (InputStateLock)
        {
            foreach (string button in PressedButtons.ToArray())
            {
                (uint _, uint up) = GetButtonFlags(button);
                SendMouse(0, 0, 0, up);
                PressedButtons.Remove(button);
            }

            foreach (int key in PressedKeys.ToArray())
            {
                SendKeyInput((ushort)key, KeyUp);
                PressedKeys.Remove(key);
            }
        }
    }

    private static bool SetButton(string button, bool down, out string? error)
    {
        error = null;
        if (button is not ("left" or "right" or "middle"))
        {
            error = "Nicht unterstützte Maustaste.";
            return false;
        }

        lock (InputStateLock)
        {
            bool alreadyPressed = PressedButtons.Contains(button);
            if (alreadyPressed == down)
            {
                return true;
            }

            (uint downFlag, uint upFlag) = GetButtonFlags(button);
            SendMouse(0, 0, 0, down ? downFlag : upFlag);
            if (down)
            {
                PressedButtons.Add(button);
            }
            else
            {
                PressedButtons.Remove(button);
            }
        }

        return true;
    }

    private static bool SetKey(int key, bool down, out string? error)
    {
        error = null;
        lock (InputStateLock)
        {
            bool alreadyPressed = PressedKeys.Contains(key);
            if (alreadyPressed == down)
            {
                return true;
            }

            SendKeyInput((ushort)key, down ? 0 : KeyUp);
            if (down)
            {
                PressedKeys.Add(key);
            }
            else
            {
                PressedKeys.Remove(key);
            }
        }

        return true;
    }

    private static bool TryLaunch(string? app, out string? error)
    {
        error = null;
        string executable = app switch
        {
            "calc" => "calc.exe",
            "notepad" => "notepad.exe",
            "explorer" => "explorer.exe",
            "paint" => "mspaint.exe",
            "terminal" => "wt.exe",
            "browser" => "msedge.exe",
            "desktop" => Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            "documents" => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "downloads" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
            _ => string.Empty
        };

        if (string.IsNullOrEmpty(executable))
        {
            error = "Nicht unterstütztes Programm.";
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo(executable) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            error = $"Programm konnte nicht gestartet werden: {ex.Message}";
            return false;
        }
    }

    private static bool TryCustomLaunch(string? command, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(command) || command.Length > 160)
        {
            error = "Ungültiger Startbefehl.";
            return false;
        }

        string[] parts = command.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        string executable = parts[0];
        string[] allowed = ["calc", "notepad", "explorer", "mspaint", "cmd", "powershell", "wt", "code", "msedge", "chrome", "firefox"];
        if (!allowed.Contains(executable, StringComparer.OrdinalIgnoreCase))
        {
            error = "Startbefehl ist nicht erlaubt.";
            return false;
        }

        try
        {
            var startInfo = new ProcessStartInfo(executable) { UseShellExecute = true };
            if (parts.Length == 2)
            {
                startInfo.Arguments = parts[1];
            }

            Process.Start(startInfo);
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            error = $"Startbefehl fehlgeschlagen: {ex.Message}";
            return false;
        }
    }

    private static bool TryWindowAction(string? action, out string? error)
    {
        error = null;
        IntPtr handle = GetForegroundWindow();
        if (handle == IntPtr.Zero)
        {
            error = "Kein aktives Fenster gefunden.";
            return false;
        }

        int command = action switch
        {
            "minimize" => 6,
            "maximize" => 3,
            "restore" => 9,
            "close" => 0,
            _ => -1
        };

        if (command == 0)
        {
            SendMessage(handle, 0x0010, IntPtr.Zero, IntPtr.Zero);
            return true;
        }

        if (command > 0 && ShowWindow(handle, command))
        {
            return true;
        }

        if (command == -1)
        {
            error = "Nicht unterstützte Fensteraktion.";
        }
        else
        {
            error = "Fensteraktion konnte nicht ausgeführt werden.";
        }

        return false;
    }

    private static bool TrySystemAction(string? action, out string? error)
    {
        error = null;
        try
        {
            ProcessStartInfo startInfo = action switch
            {
                "lock" => new ProcessStartInfo("rundll32.exe", "user32.dll,LockWorkStation")
                {
                    UseShellExecute = false
                },
                "sleep" => new ProcessStartInfo("rundll32.exe", "powrprof.dll,SetSuspendState 0,1,0")
                {
                    UseShellExecute = false
                },
                "restart" => new ProcessStartInfo("shutdown.exe", "/r /t 3")
                {
                    UseShellExecute = false
                },
                "shutdown" => new ProcessStartInfo("shutdown.exe", "/s /t 3")
                {
                    UseShellExecute = false
                },
                _ => throw new InvalidOperationException("Nicht unterstützte PC-Aktion.")
            };

            Process.Start(startInfo);
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            error = $"PC-Aktion fehlgeschlagen: {ex.Message}";
            return false;
        }
    }

    private static void SendText(string text)
    {
        foreach (char character in text)
        {
            SendKeyInput(character, KeyUnicode);
            SendKeyInput(character, KeyUnicode | KeyUp);
        }
    }

    private static bool TryGetInt(JsonElement message, string name, int min, int max, out int value)
    {
        value = 0;
        return message.ValueKind == JsonValueKind.Object &&
               message.TryGetProperty(name, out JsonElement element) &&
               element.TryGetInt32(out value) &&
               value >= min &&
               value <= max;
    }

    private static (uint Down, uint Up) GetButtonFlags(string button) => button switch
    {
        "left" => (MouseLeftDown, MouseLeftUp),
        "right" => (MouseRightDown, MouseRightUp),
        "middle" => (MouseMiddleDown, MouseMiddleUp),
        _ => throw new InvalidOperationException("Unbekannte Maustaste.")
    };

    private static void SendMouse(int dx, int dy, int data, uint flags)
    {
        var input = new Input
        {
            Type = InputMouse,
            Union = new InputUnion
            {
                Mouse = new MouseInput
                {
                    Dx = dx,
                    Dy = dy,
                    MouseData = unchecked((uint)data),
                    Flags = flags
                }
            }
        };
        Send([input]);
    }

    private static void SendKeyInput(ushort key, uint flags)
    {
        var input = new Input
        {
            Type = InputKeyboard,
            Union = new InputUnion
            {
                Keyboard = new KeyboardInput
                {
                    VirtualKey = (flags & KeyUnicode) != 0 ? (ushort)0 : key,
                    ScanCode = (flags & KeyUnicode) != 0 ? key : (ushort)0,
                    Flags = flags
                }
            }
        };
        Send([input]);
    }

    private static void Send(Input[] inputs)
    {
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
        if (sent != inputs.Length)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows hat die Eingabe nicht angenommen.");
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint numberOfInputs, Input[] inputs, int sizeOfInput);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public MouseInput Mouse;

        [FieldOffset(0)]
        public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }
}
