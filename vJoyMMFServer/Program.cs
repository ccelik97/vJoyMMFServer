// No "using vJoyInterfaceWrap;" !!! We are using late-binding.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace vJoyMMFServer // Changed to the correct namespace
{
    // Your command classes remain unchanged. They are perfect.
    public abstract class vJoyCommand {
        public uint DeviceId { get; set; } = 1;
        public abstract void Execute(dynamic joystick, Type hidUsagesType);
    }
    public class AxisCommand : vJoyCommand {
        public string AxisName { get; set; }
        public uint Value { get; set; }
        public override void Execute(dynamic joystick, Type hidUsagesType) {
            dynamic usage = Enum.Parse(hidUsagesType, "HID_USAGE_" + AxisName.ToUpper());
            joystick.SetAxis((int)Value, DeviceId, usage);
            Console.WriteLine($"OK: Set Device {DeviceId}, Axis {AxisName} to {Value}");
        }
    }
    public class ButtonCommand : vJoyCommand {
        public uint ButtonId { get; set; }
        public bool IsPressed { get; set; }
        public override void Execute(dynamic joystick, Type hidUsagesType) {
            joystick.SetBtn(IsPressed, DeviceId, ButtonId);
            Console.WriteLine($"OK: Set Device {DeviceId}, Button {ButtonId} to {(IsPressed ? "Pressed" : "Unpressed")}");
        }
    }
    
    class Program
    {
        // Your original static members are all here.
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        private static Assembly? _vjoyWrapperAssembly;
        private static dynamic? _joystick;
        private static Type? _hidUsagesType;
        private static readonly string[] AxisIdToName = { "", "X", "Y", "Z", "Rx", "Ry", "Rz", "sl0", "sl1" };

        // New constants for our MMF communication
        private const string MapName = "VJoyCommandBus";
        private const string EventName = "VJoyCommandEvent";
        private const int MapSize = 1024; // 1KB buffer for commands

        static int Main(string[] args)
        {
            // First, perform your one-time vJoy initialization.
            Console.WriteLine("vJoy MMF Daemon starting...");
            if (!InitializeVJoy()) 
            {
                Console.Error.WriteLine("FATAL: vJoy Initialization Failed.");
                // Give a moment for the user to see the error if running in a visible console.
                Thread.Sleep(5000); 
                return -1;
            }
            Console.WriteLine("vJoy Initialized Successfully.");
            
            // Now, set up the MMF and Event Handle for IPC.
            var commandEvent = new EventWaitHandle(false, EventResetMode.AutoReset, EventName);
            using (var mmf = MemoryMappedFile.CreateOrOpen(MapName, MapSize))
            {
                using (var accessor = mmf.CreateViewAccessor())
                {
                    Console.WriteLine("Daemon ready. Waiting for commands via Shared Memory...");
                    while (true)
                    {
                        // Sleep with 0% CPU until AHK signals us.
                        commandEvent.WaitOne(); 

                        // Woken up! Read the command string from shared memory.
                        int stringLength = accessor.ReadInt32(0);
                        if (stringLength > 0 && stringLength < MapSize - 4)
                        {
                            byte[] buffer = new byte[stringLength];
                            accessor.ReadArray(4, buffer, 0, stringLength);
                            string commandLine = Encoding.UTF8.GetString(buffer);

                            // Split the string into an array and pass it to your existing parser.
                            string[] commandArgs = commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                            ProcessArgs(commandArgs);
                        }
                    }
                }
            }
        }

        // Your original ProcessArgs method is used here, virtually unchanged.
        private static void ProcessArgs(string[] args)
        {
            var commandsToRun = new List<vJoyCommand>();
            uint currentDeviceId = 1;
            try {
                for (int i = 0; i < args.Length; i++) {
                    if (args[i] == "--device") { currentDeviceId = uint.Parse(args[++i]); continue; }
                    if (args[i] == "--axis" || args[i] == "--axis-name") {
                        var cmd = new AxisCommand { DeviceId = currentDeviceId };
                        string axisIdentifier = args[++i];
                        if (args[i - 1] == "--axis") {
                            uint axisId = uint.Parse(axisIdentifier);
                            if (axisId < 1 || axisId > AxisIdToName.Length - 1) throw new ArgumentException($"Invalid axis ID: {axisId}");
                            cmd.AxisName = AxisIdToName[axisId];
                        } else { cmd.AxisName = axisIdentifier; }
                        i++;
                        if (args[i] == "--percent") {
                            int percent = int.Parse(args[++i]);
                            if (percent < 0 || percent > 100) throw new ArgumentException("Percentage must be 0-100.");
                            cmd.Value = (uint)Math.Round((percent / 100.0) * 32767);
                        } else if (args[i] == "--value") { cmd.Value = uint.Parse(args[++i]); }
                        commandsToRun.Add(cmd);
                    }
                    else if (args[i] == "--button") {
                        var cmd = new ButtonCommand { DeviceId = currentDeviceId };
                        cmd.ButtonId = uint.Parse(args[++i]);
                        i++;
                        if (args[i] == "--state") {
                            string stateStr = args[++i].ToLower();
                            if (stateStr == "p" || stateStr == "pressed") cmd.IsPressed = true;
                            else if (stateStr == "u" || stateStr == "unpressed") cmd.IsPressed = false;
                            else throw new ArgumentException($"Invalid state: {stateStr}");
                        } else if (args[i] == "--value") { cmd.IsPressed = (int.Parse(args[++i]) == 1); }
                        commandsToRun.Add(cmd);
                    }
                }
            }
            catch (Exception ex) { Console.Error.WriteLine($"Error parsing command: '{string.Join(" ", args)}'. Details: {ex.Message}"); return; }
            if (commandsToRun.Count > 0) {
                var commandsByDevice = new Dictionary<uint, List<vJoyCommand>>();
                foreach (var cmd in commandsToRun) { if (!commandsByDevice.ContainsKey(cmd.DeviceId)) { commandsByDevice[cmd.DeviceId] = new List<vJoyCommand>(); } commandsByDevice[cmd.DeviceId].Add(cmd); }
                foreach (var deviceBatch in commandsByDevice) { if (AcquireDevice(deviceBatch.Key)) { foreach (var cmd in deviceBatch.Value) { cmd.Execute(_joystick!, _hidUsagesType!); } } }
            }
        }

        // Your original supporting methods are here, completely UNCHANGED.
        private static void ShowHelp() { /* Not used in daemon mode, but safe to keep */ }
        private static bool AcquireDevice(uint deviceId) {
            // Using dynamic here means we don't need a compile-time reference.
            int status = Convert.ToInt32(_joystick!.GetVJDStatus(deviceId));
            if (status != 1 && status != 0) { return false; }
            if (!_joystick.AcquireVJD(deviceId)) { return false; }
            return true;
        }
        private static bool InitializeVJoy() {
            if (_joystick != null) return true;
            string vjoyInstallPath;
            try {
                using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{8E31F76F-74C3-47F1-9550-E041EEDC5FBB}_is1")) {
                    if (key?.GetValue("InstallLocation") == null) { Console.Error.WriteLine("Error: vJoy not found in registry."); return false; }
                    vjoyInstallPath = key.GetValue("InstallLocation")!.ToString()!;
                }
            } catch (Exception ex) { Console.Error.WriteLine($"Error accessing registry: {ex.Message}"); return false; }
            string arch = Environment.Is64BitProcess ? "x64" : "x86";
            string nativeDllPath = Path.Combine(vjoyInstallPath, arch, "vJoyInterface.dll");
            string wrapperDllPath = Path.Combine(vjoyInstallPath, arch, "vJoyInterfaceWrap.dll");
            if (!File.Exists(nativeDllPath) || !File.Exists(wrapperDllPath)) { Console.Error.WriteLine("Error: vJoy DLLs not found at expected path."); return false; }
            try {
                if (LoadLibrary(nativeDllPath) == IntPtr.Zero) { throw new DllNotFoundException($"Failed to load native DLL. Error: {Marshal.GetLastWin32Error()}"); }
                _vjoyWrapperAssembly = Assembly.LoadFrom(wrapperDllPath);
            } catch (Exception ex) { Console.Error.WriteLine($"Error loading DLLs: {ex.Message}"); return false; }
            Type? vJoyType = _vjoyWrapperAssembly.GetType("vJoyInterfaceWrap.vJoy");
            if (vJoyType == null) { return false; }
            _joystick = Activator.CreateInstance(vJoyType);
            _hidUsagesType = _vjoyWrapperAssembly.GetType("HID_USAGES");
            if (_hidUsagesType == null) { return false; }
            return true;
        }
    }
}