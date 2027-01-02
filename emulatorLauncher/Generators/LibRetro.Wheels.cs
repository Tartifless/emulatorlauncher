using System.Collections.Generic;
using System.Linq;
using System.IO;
using EmulatorLauncher.Common.FileFormats;
using EmulatorLauncher.Common;
using System.Reflection;

namespace EmulatorLauncher.Libretro
{
    partial class LibRetroGenerator : Generator
    {
        /// <summary>
        /// Injects wheel settings
        /// </summary>
        /// <param name="retroarchConfig"></param>
        /// <param name="wheelDeviceType"></param>
        /// <param name="standardDeviceType"></param>
        /// <param name="core"></param>
        private void SetupWheels(ConfigFile retroarchConfig, string wheelDeviceType, string standardDeviceType, string core)
        {
            if (!SystemConfig.getOptBoolean("use_wheel"))
                return;

            SimpleLogger.Instance.Info("[WHEELS] Wheels enabled, searching for wheels.");

            var usableWheels = Wheel.GetConnectedWheels(this.Controllers);

            if (usableWheels.Count < 1)
                return;

            var filteredWheels = new List<Wheel>();

            foreach (var wheel in usableWheels)
            {
                // XInput wheels are standard gamepads (steering = left stick, pedals = triggers): keep the controller mapping
                var ctrl = this.Controllers.FirstOrDefault(c => !c.IsKeyboard && c.DeviceIndex == wheel.ControllerIndex);
                if (ctrl != null && ctrl.IsXInputDevice)
                {
                    SimpleLogger.Instance.Info("[WHEELS] " + wheel.Name + " is an XInput device, the controller mapping is used.");
                    continue;
                }

                string wheeltype = wheel.Type.ToString();
                SimpleLogger.Instance.Info("[WHEELS] Looking for mapping for " + wheeltype);

                Dictionary<string, string> wheelbuttonMap = new Dictionary<string, string>();

                // Mapping of the core first, then the default one (user\inputmapping before the RetroBat files)
                YmlContainer wheelMapping = null;
                foreach (string fileName in new string[] { "libretro_" + core + "_wheels.yml", "libretro_default_wheels.yml" })
                {
                    string mappingFile = Wheel.GetMappingFile(fileName);
                    if (mappingFile == null)
                        continue;

                    wheelMapping = YmlFile.Load(mappingFile).Elements
                                          .OfType<YmlContainer>()
                                          .FirstOrDefault(c => c.Name == wheeltype);

                    if (wheelMapping != null)
                    {
                        SimpleLogger.Instance.Info("[WHEELS] Mapping for " + wheeltype + " found in " + mappingFile);
                        break;
                    }
                }

                if (wheelMapping == null)
                {
                    SimpleLogger.Instance.Info("[WHEELS] No mapping exists for wheel " + wheeltype);
                    continue;
                }

                foreach (var mapEntry in wheelMapping.Elements.OfType<YmlElement>())
                {
                    if (string.IsNullOrEmpty(mapEntry.Value) || mapEntry.Value == "nul")
                        continue;

                    wheelbuttonMap[mapEntry.Name] = mapEntry.Value;
                }

                if (wheelbuttonMap.Count == 0)
                {
                    SimpleLogger.Instance.Info("[WHEELS] Wheel mapping is empty for " + wheeltype);
                    continue;
                }

                wheel.ButtonMapping = wheelbuttonMap;
                filteredWheels.Add(wheel);
            }
            
            usableWheels = filteredWheels;

            if (usableWheels.Count < 1)
            {
                SimpleLogger.Instance.Info("[WHEELS] No mapping found for any wheel in yml files for the core " + core);
                return;
            }

            // The wheel mapping is fixed: no RetroBat remap (game, system or layout) on top of it
            _noCoreRemap = true;

            // Clean up unused mapping after last wheel used
            for (int i = 1; i < 17; i++)
            {
                foreach (string button in RAButtons)
                {
                    retroarchConfig["input_player" + i + "_" + button + "_axis"] = "nul";
                    retroarchConfig["input_player" + i + "_" + button + "_btn"] = "nul";
                }
            }

            // Check if first wheel supports inputdriver defined, else change driver
            string inputDriver = retroarchConfig["input_joypad_driver"];
            if (inputDriver != null)
                SimpleLogger.Instance.Info("[WHEELS] Current input driver : " + inputDriver + ", checking if compatible with wheel.");

            if (inputDriver != null)
            {
                var wheel1 = usableWheels[0];
                if (wheel1.ButtonMapping.ContainsKey("driver"))
                {
                    if (!wheel1.ButtonMapping["driver"].Contains(inputDriver))
                    {
                        string newDriver = (wheel1.ButtonMapping["driver"].Split(','))[0];
                        retroarchConfig["input_joypad_driver"] = newDriver;
                        SimpleLogger.Instance.Info("[WHEELS] Input driver switched to " + newDriver);
                    }
                    else
                        SimpleLogger.Instance.Info("[WHEELS] No need to change input driver.");
                }
            }

            inputDriver = retroarchConfig["input_joypad_driver"];

            int playerIndex = 1;
            foreach (var wheel in usableWheels)
            {
                if (inputDriver == "sdl2" && wheel.SDLIndex > -1)
                    retroarchConfig[string.Format("input_player{0}_joypad_index", playerIndex)] = wheel.SDLIndex.ToString();
                else if ((inputDriver == "dinput" || inputDriver == "xinput") && wheel.DinputIndex > -1)
                    retroarchConfig[string.Format("input_player{0}_joypad_index", playerIndex)] = wheel.DinputIndex.ToString();

                if (SystemConfig.getOptBoolean("wheel_use_standard_gamepad"))
                    retroarchConfig["input_libretro_device_p" + playerIndex] = standardDeviceType;
                else
                    retroarchConfig["input_libretro_device_p" + playerIndex] = wheelDeviceType;

                // Steering must not also press the D-pad
                retroarchConfig["input_player" + playerIndex + "_analog_dpad_mode"] = "0";

                // The xinput driver of RetroArch reads non XInput devices with DirectInput
                int[] sdlAxes = null;
                var wheelCtrl = this.Controllers.FirstOrDefault(c => !c.IsKeyboard && c.DeviceIndex == wheel.ControllerIndex);
                if (wheelCtrl != null && (inputDriver == "dinput" || inputDriver == "xinput"))
                    sdlAxes = Wheel.GetSdlAxisIndexes(wheelCtrl);

                foreach (var buttonmap in wheel.ButtonMapping)
                {
                    if (!RAButtons.Contains(buttonmap.Key))
                        continue;
                    else
                    {
                        string value = buttonmap.Value;
                        string key = buttonmap.Key;
                        if (value.StartsWith("+") || value.StartsWith("-"))
                            retroarchConfig["input_player" + playerIndex + "_" + key + "_axis"] = sdlAxes == null ? value : GetDinputAxis(value, sdlAxes);
                        else
                            retroarchConfig["input_player" + playerIndex + "_" + key + "_btn"] = value;
                    }
                }

                playerIndex++;
            }
        }

        /// <summary>
        /// Converts an SDL axis (numbered without gap) to the fixed RetroArch dinput axis: X, Y, Z, Rx, Ry, Rz, Slider 1, Slider 2
        /// </summary>
        private static string GetDinputAxis(string value, int[] sdlAxes)
        {
            int slot = System.Array.IndexOf(sdlAxes, value.Substring(1).ToInteger());
            if (slot < 0)
            {
                SimpleLogger.Instance.Warning("[WHEELS] Axis " + value + " not found on the wheel.");
                return "nul";
            }

            return value.Substring(0, 1) + slot;
        }

        private readonly List<string> RAButtons = new List<string>()
        { 
            "a", "b", "down", "l", "l2", "l3", "l_x_minus", "l_x_plus", "l_y_minus", "l_y_plus", "left", "r", "r2", "r3", 
            "r_x_minus", "r_x_plus", "r_y_minus", "r_y_plus", "right", "select", "start", "turbo", "up", "x", "y"
        };

    }
}