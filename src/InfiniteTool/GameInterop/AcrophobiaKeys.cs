using PropertyChanged;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace InfiniteTool.GameInterop
{
    /// <summary>
    /// Which keyboard key / mouse button and controller button mean jump and crouch for Acrophobia. Halo Infinite
    /// keeps its bindings with the account (nothing readable on disk), so these are set to match them. Saved to
    /// acrophobia.cfg next to keybinds.cfg.
    /// </summary>
    [AddINotifyPropertyChangedInterface]
    public class AcrophobiaKeys
    {
        private const string ConfigFile = "acrophobia.cfg";

        /// <summary>Controller buttons (XInput masks) by name, in menu order.</summary>
        public static readonly IReadOnlyList<(string Name, ushort Mask)> PadButtons = new (string, ushort)[]
        {
            ("A", 0x1000), ("B", 0x2000), ("X", 0x4000), ("Y", 0x8000),
            ("Left Bumper", 0x0100), ("Right Bumper", 0x0200), ("Left Stick", 0x0040), ("Right Stick", 0x0080),
            ("D-pad Up", 0x0001), ("D-pad Down", 0x0002), ("D-pad Left", 0x0004), ("D-pad Right", 0x0008),
            ("None", 0),
        };

        /// <summary>Windows virtual-key code (mouse buttons included: 1 left, 2 right, 4 middle, 5/6 side).</summary>
        public int JumpKey { get; set; } = 0x20;
        public string JumpKeyName { get; set; } = "Space";
        public int CrouchKey { get; set; } = 0xA2;
        public string CrouchKeyName { get; set; } = "Left Ctrl";
        public ushort JumpPad { get; set; } = 0x1000;
        public ushort CrouchPad { get; set; } = 0x2000;

        public string JumpKeyText => $"Jump Key: {JumpKeyName}";
        public string CrouchKeyText => $"Crouch Key: {CrouchKeyName}";
        public string JumpPadText => $"Controller Jump: {PadName(JumpPad)}";
        public string CrouchPadText => $"Controller Crouch: {PadName(CrouchPad)}";

        public static string PadName(ushort mask) => PadButtons.FirstOrDefault(b => b.Mask == mask).Name ?? $"0x{mask:X4}";

        public void SetJumpKey(int vk, string name) { JumpKey = vk; JumpKeyName = name; Save(); }
        public void SetCrouchKey(int vk, string name) { CrouchKey = vk; CrouchKeyName = name; Save(); }

        // object parameters: Avalonia binds a method as a command only with no parameter or one object parameter.
        public void SetJumpPad(object? name) { JumpPad = MaskOf(name); Save(); }
        public void SetCrouchPad(object? name) { CrouchPad = MaskOf(name); Save(); }

        private static ushort MaskOf(object? name) => PadButtons.FirstOrDefault(b => b.Name == name?.ToString()).Mask;

        public static AcrophobiaKeys Load()
        {
            var keys = new AcrophobiaKeys();
            try
            {
                var file = Path.Combine(Environment.CurrentDirectory, ConfigFile);
                if (!File.Exists(file))
                    return keys;
                foreach (var line in File.ReadAllLines(file))
                {
                    var parts = line.Split('=', 2);
                    if (parts.Length != 2)
                        continue;
                    var value = parts[1];
                    switch (parts[0])
                    {
                        case "jumpKey": keys.JumpKey = int.Parse(value, CultureInfo.InvariantCulture); break;
                        case "jumpKeyName": keys.JumpKeyName = value; break;
                        case "crouchKey": keys.CrouchKey = int.Parse(value, CultureInfo.InvariantCulture); break;
                        case "crouchKeyName": keys.CrouchKeyName = value; break;
                        case "jumpPad": keys.JumpPad = ushort.Parse(value, CultureInfo.InvariantCulture); break;
                        case "crouchPad": keys.CrouchPad = ushort.Parse(value, CultureInfo.InvariantCulture); break;
                    }
                }
            }
            catch
            {
                // keep the defaults
            }
            return keys;
        }

        private void Save()
        {
            try
            {
                File.WriteAllLines(Path.Combine(Environment.CurrentDirectory, ConfigFile), new[]
                {
                    $"jumpKey={JumpKey}", $"jumpKeyName={JumpKeyName}", $"crouchKey={CrouchKey}", $"crouchKeyName={CrouchKeyName}",
                    $"jumpPad={JumpPad}", $"crouchPad={CrouchPad}",
                });
            }
            catch
            {
                // not saved; still applies for this session
            }
        }
    }
}
