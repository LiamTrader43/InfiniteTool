using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using InfiniteTool.GameInterop.TriggerOverlay;
using InfiniteTool.Keybinds;
using Microsoft.Extensions.Logging;
using PropertyChanged;
using System;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace InfiniteTool
{

    [DoNotNotify]
    public partial class MainWindow : Window
    {
        private readonly ILogger<MainWindow> logger;

        public GameContext Game { get; set; }

        public MainWindow(GameContext context, ILogger<MainWindow> logger)
        {
            InitializeComponent();
            this.Game = context;
            this.DataContext = context;
            this.logger = logger;
            this.Loaded += MainWindow_Loaded;
            // Take the trigger overlay back out of the game when the tool closes.
            this.Closed += (_, _) => this.Game.TriggerOverlay.Dispose();

            this.PointerMoved += InputElement_OnPointerMoved;
            this.PointerPressed += InputElement_OnPointerPressed;
            this.PointerReleased += InputElement_OnPointerReleased;
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            KeyBinds.Initialize(this);
        }

        private void points_Click(object sender, RoutedEventArgs e)
        {
            this.Game.Instance.SetEquipmentPoints(45);
        }

        private void equipment_Click(object sender, RoutedEventArgs e)
        {
            this.Game.Instance.UnlockAllEquipment();
        }

        private void equipmentReset_Click(object sender, RoutedEventArgs e)
        {
            this.Game.Instance.ResetAllEquipment();
        }

        private void weapon_Click(object sender, RoutedEventArgs e)
        {
            if (this.Game.SelectedWeapon == null)
                return;

            this.Game.Instance.SpawnWeapon(this.Game.SelectedWeapon);
        }

        private void vehicle_Click(object sender, RoutedEventArgs e)
        {
            if (this.Game.SelectedVehicle == null)
                return;

            this.Game.Instance.SpawnVehicle(this.Game.SelectedVehicle);
        }

        private void biped_Click(object sender, RoutedEventArgs e)
        {
            if (this.Game.SelectedBiped == null)
                return;

            this.Game.Instance.SpawnBiped(this.Game.SelectedBiped);
        }

        private void refreshPersistence_Click(object sender, RoutedEventArgs e)
        {
            this.Game.RefreshPersistence();
        }

        private async void saveProgression_Click(object sender, RoutedEventArgs e)
        {
            await this.Game.SavePersistence(this);
        }

        private async void loadProgression_Click(object sender, RoutedEventArgs e)
        {
            await this.Game.LoadPersistence(this);
        }

        private void aboutMenu_Click(object sender, RoutedEventArgs e)
        {
            var about = new About();
            about.Show();
        }

        // Lists the level's BSPs under the two fixed options each time the "Show BSPs" menu opens.
        private void bspPicker_SubmenuOpened(object? sender, RoutedEventArgs e)
        {
            if (sender is not MenuItem picker || !ReferenceEquals(e.Source, picker))
                return;

            const string listed = "bsp";
            foreach (var old in picker.Items.OfType<Control>().Where(c => Equals(c.Tag, listed)).ToList())
                picker.Items.Remove(old);

            var overlay = this.Game.TriggerOverlay;
            var choices = overlay.BspChoices;
            if (choices.Count == 0)
            {
                picker.Items.Add(new MenuItem { Header = "No BSPs yet (turn on BSP Edge Overlay in a level)", IsEnabled = false, Tag = listed });
                return;
            }

            foreach (var choice in choices)
            {
                var check = new CheckBox { IsHitTestVisible = false };
                check.Bind(ToggleButton.IsCheckedProperty, new Binding(nameof(BspChoice.IsChecked)) { Source = choice, Mode = BindingMode.OneWay });
                var item = new MenuItem { Tag = listed, StaysOpenOnClick = true, Icon = check };
                item.Bind(MenuItem.HeaderProperty, new Binding(nameof(BspChoice.Label)) { Source = choice, Mode = BindingMode.OneWay });
                item.Click += (_, _) => overlay.ToggleBsp(choice);
                picker.Items.Add(item);
            }
        }

        private async void acroJumpKey_Click(object? sender, RoutedEventArgs e)
        {
            if (await CaptureAcrophobiaKey("jump") is (int vk, string name))
                this.Game.Acrophobia.Keys.SetJumpKey(vk, name);
        }

        private async void acroCrouchKey_Click(object? sender, RoutedEventArgs e)
        {
            if (await CaptureAcrophobiaKey("crouch") is (int vk, string name))
                this.Game.Acrophobia.Keys.SetCrouchKey(vk, name);
        }

        // A single key (modifiers like Left Ctrl count on their own) or a right/middle/side mouse button.
        // Left click is left out so clicking the window doesn't bind it; Esc cancels.
        private async Task<(int Vk, string Name)?> CaptureAcrophobiaKey(string action)
        {
            (int, string)? result = null;
            var dialog = new Window
            {
                Title = "Acrophobia " + action,
                Content = new TextBlock
                {
                    Text = $"Press the key or mouse button {action} is bound to in Halo.\nEsc cancels.",
                    Margin = new Thickness(20),
                    TextAlignment = Avalonia.Media.TextAlignment.Center,
                },
                SizeToContent = SizeToContent.WidthAndHeight,
                CanResize = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
            };
            dialog.AddHandler(KeyDownEvent, (_, ke) =>
            {
                ke.Handled = true;
                if (ke.Key == Key.Escape)
                {
                    dialog.Close();
                    return;
                }
                var vk = Avalonia.Win32.Input.KeyInterop.VirtualKeyFromKey(ke.Key);
                if (vk != 0)
                {
                    result = (vk, KeyName(ke.Key.ToString()));
                    dialog.Close();
                }
            }, RoutingStrategies.Tunnel);
            dialog.AddHandler(PointerPressedEvent, (_, pe) =>
            {
                (int vk, string name) = pe.GetCurrentPoint(dialog).Properties.PointerUpdateKind switch
                {
                    PointerUpdateKind.RightButtonPressed => (0x02, "Right Mouse"),
                    PointerUpdateKind.MiddleButtonPressed => (0x04, "Middle Mouse"),
                    PointerUpdateKind.XButton1Pressed => (0x05, "Mouse 4"),
                    PointerUpdateKind.XButton2Pressed => (0x06, "Mouse 5"),
                    _ => (0, ""),
                };
                if (vk != 0)
                {
                    pe.Handled = true;
                    result = (vk, name);
                    dialog.Close();
                }
            }, RoutingStrategies.Tunnel);
            await dialog.ShowDialog(this);
            return result;

            // "LeftCtrl" -> "Left Ctrl"
            static string KeyName(string key) => System.Text.RegularExpressions.Regex.Replace(key, "(?<=[a-z])(?=[A-Z0-9])", " ");
        }

        private void openLogLocation_Click(object sender, RoutedEventArgs e)
        {
            Process.Start("explorer.exe", string.Format("/select,\"{0}\"", (Application.Current as App).LogLocation));
        }

        private void ejectMombasa_Click(object sender, RoutedEventArgs e)
        {
            //MessageBox.Show("Ejecting from the process will cause this tool to cease functioning until the game or the tool is restarted");
            this.Game.Instance.RemoteProcess.EjectMombasa();
        }

        public void toggleMapResetOnLoad(object? sender, PointerReleasedEventArgs e)
        {
            this.Game.MapResetOnLoad = !this.Game.MapResetOnLoad;
        }

        public void toggleRestartMissionOnLoad(object? sender, PointerReleasedEventArgs e)
        {
            this.Game.RestartMissionOnLoad = !this.Game.RestartMissionOnLoad;
        }

        public void ToggleAdvancedMode(object? sender, PointerReleasedEventArgs args)
        {
            this.Game.AdvancedMode = !this.Game.AdvancedMode;

            if (args.KeyModifiers.HasFlag(KeyModifiers.Control))
                this.Game.ReallyAdvancedMode = !this.Game.ReallyAdvancedMode;
        }

        private void replInvoke_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var fnptr = GetValueFromHexBox("func");
                var arg0 = GetValueFromHexBox("arg0");
                var arg1 = GetValueFromHexBox("arg1");
                var arg2 = GetValueFromHexBox("arg2");
                var arg3 = GetValueFromHexBox("arg3");

                var proc = this.Game.Instance.RemoteProcess;

                this.Game.Instance.PrepareForScriptCalls();

                var sw = Stopwatch.StartNew();
                var result = proc.CallFunction<nint>(fnptr.Value, arg0, arg1, arg2, arg3);

                SetResult($"Invoke response after {sw.ElapsedMilliseconds}ms\r\n{result.Item2:x16}");
            }
            catch(Exception ex)
            {
                SetResult("Exception Cought\r\n" + ex.ToString());
            }

            nint? GetValueFromHexBox(string name)
            {
                var box = this.Find<TextBox>(name);

                if (box == null)
                    throw new Exception($"Couldn't find textbox '{name}'");

                if (string.IsNullOrWhiteSpace(box.Text))
                    return null;

                return (nint)Convert.ToInt64(box.Text, 16);
            }

            void SetResult(string content)
            {
                this.Find<TextBox>("replResult").Text = content;
            }
        }

        private void writeInvoke_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var data1 = GetDataFromHexBox("data1");
                var data2 = GetDataFromHexBox("data2");

                var proc = this.Game.Instance.RemoteProcess;

                var len = 65535;

                if(data1 != null)
                    len += data1.Length;

                if (data2 != null)
                    len += data2.Length;

                if(len == 0)
                {
                    SetResult("Nothing written");
                    return;
                }

                var basis = proc.Allocate(len);

                var sw = Stopwatch.StartNew();
                var sb = new StringBuilder();

                if(data1 != null)
                {
                    proc.WriteSpanAt<byte>(basis, data1);
                    sb.Append($"Wrote Data1 - {data1.Length} bytes at {basis:x}");
                    basis += data1.Length;
                }

                if (data2 != null)
                {
                    proc.WriteSpanAt<byte>(basis, data2);
                    sb.Append($"Wrote Data2 - {data2.Length} bytes at {basis:x}");
                    basis += data2.Length;
                }

                SetResult(sb.ToString());
            }
            catch (Exception ex)
            {
                SetResult("Exception Cought\r\n" + ex.ToString());
            }

            byte[]? GetDataFromHexBox(string name)
            {
                var box = this.Find<TextBox>(name);

                if (box == null)
                    throw new Exception($"Couldn't find textbox '{name}'");

                if (string.IsNullOrWhiteSpace(box.Text))
                    return null;


                return BitConverter.GetBytes((nint)Convert.ToInt64(box.Text, 16));
            }

            void SetResult(string content)
            {
                this.Find<TextBox>("writeResult").Text = content;
            }
        }

        private bool reading = false;
        private void readInvoke_Click(object sender, RoutedEventArgs e)
        {
            var addr = GetDataFromHexBox("data3");


            if (reading)
            {
                reading = false;
                return;
            }

            this.Find<TextBox>("readResult").Text = string.Empty;
            reading = true;
            _ = ReadLoop(addr);

            nint GetDataFromHexBox(string name)
            {
                var box = this.Find<TextBox>(name);

                if (box == null)
                    throw new Exception($"Couldn't find textbox '{name}'");

                if (string.IsNullOrWhiteSpace(box.Text))
                    return 0;


                return (nint)Convert.ToInt64(box.Text, 16);
            }
        }

        private async Task ReadLoop(nint addr)
        {
            nint lastResult = 0;
            var proc = this.Game.Instance.RemoteProcess;

            while (reading)
            {

                try
                {
                    proc.ReadAt<nint>(addr, out var val);

                    if(lastResult != val)
                    {
                        SetResult(Convert.ToHexString(MemoryMarshal.CreateSpan(ref Unsafe.As<nint, byte>(ref val), 8)));
                        lastResult = val;
                    }

                    await Task.Delay(10);
                }
                catch (Exception ex)
                {
                }
            }

            void SetResult(string content)
            {
                this.Find<TextBox>("readResult").Text += "\r\n" + content;
            }
        }


        private async void dumpExe_Click(object sender, RoutedEventArgs e)
        {
            var proc = this.Game.Instance.RemoteProcess;

            var start = 0;
            var size = 75_002_792;//proc.Process.MainModule.ModuleMemorySize;

            var result = await GetTopLevel(this).StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save location"
            });

            if(result != null)
            {
                using var file = await result.OpenWriteAsync();

                WriteTo(file);
            }

            void WriteTo(Stream file)
            {
                var buf = new byte[4096].AsSpan();

                try
                {
                    proc.SuspendAppThreads();
                    while (size > 0)
                    {
                        var count = Math.Min(size, 4096);
                        var slice = buf.Slice(0, count);

                        proc.ReadSpan(start, slice);
                        file.Write(slice);

                        size -= count;
                        start += count;
                    }
                }
                catch
                {

                }
                finally
                {
                    proc.ResumeAppThreads();
                }


                file.Close();
            }
        }

        private bool _mouseDownForWindowMoving = false;
        private PointerPoint _originalPoint;

        private void InputElement_OnPointerMoved(object? sender, PointerEventArgs e)
        {
            if (!_mouseDownForWindowMoving) return;

            PointerPoint currentPoint = e.GetCurrentPoint(this);
            Position = new PixelPoint(Position.X + (int)(currentPoint.Position.X - _originalPoint.Position.X),
                Position.Y + (int)(currentPoint.Position.Y - _originalPoint.Position.Y));
        }

        private void InputElement_OnPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (e.Source is not Border b) return;

            if (b.Parent is not Menu) return;

            if (WindowState == WindowState.Maximized || WindowState == WindowState.FullScreen) return;

            _mouseDownForWindowMoving = true;
            _originalPoint = e.GetCurrentPoint(this);
        }

        private void InputElement_OnPointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            _mouseDownForWindowMoving = false;
        }
    }
}
