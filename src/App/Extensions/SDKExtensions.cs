using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WLVPN.Interfaces;
using WLVPN.Properties;
using Serilog;
using MessageBoxOptions = WLVPN.Enums.MessageBoxOptions;
using System.Globalization;
using VpnSDK.Interfaces;
using VpnSDK;
using VpnSDK.Enums;

namespace WLVPN.Extensions
{
    public static class SDKExtensions
    {
        private static CancellationTokenSource TokenSource { get; set; }
        private static IDialogManager _dialog = AppBootstrapper.ContainerInstance.GetInstance<IDialogManager>();
        private const string BestAvailable = "bestavailable";

        /// <summary>
        /// Gets a value indicating whether this Windows version supports OpenVPN Data Channel Offload (DCO). Evaluated once.
        /// </summary>
        public static bool IsDcoSupported { get; } = CheckDcoSupport();

        // PQC and DCO apply only when their protocol is selected, as in the UI. In Automatic a failed PQC key exchange
        // would fall back to IKEv2 or OpenVPN without PQC, even with "Disconnect if PQC fails" on.
        private static bool UsePqc => Properties.Settings.Default.UsePQC
            && Properties.Settings.Default.ConnectionProtocol == NetworkConnectionType.WireGuard;

        // DCO is also skipped with Scramble (the builder throws if both are on) and with double hop (the SDK throws for a
        // single OpenVPN configuration), so those connections run as standard OpenVPN instead of failing.
        private static bool UseDco => IsDcoSupported
            && Properties.Settings.Default.ConnectionProtocol == NetworkConnectionType.OpenVPN
            && Properties.Settings.Default.OpenVpnDCO
            && !Properties.Settings.Default.Scramble
            && !Properties.Settings.Default.IsDoubleHopEnabled;

        public static CancellationTokenSource GetCancellationTokenSource(this ISDK sdk)
        {
            return TokenSource;
        }

        public static void SetLocation(this ISDK sdk, ILocation location)
        {

            if (Settings.Default.SelectedCountry != location?.CountryCode)
            {
                Settings.Default.SelectedCountry = location?.CountryCode;
            }

            if (Settings.Default.SelectedCity != location?.CityCode)
            {
                Settings.Default.SelectedCity = location?.CityCode;
            }

            Settings.Default.SelectedDestination = location;
            Properties.Settings.Default.Save();
        }


        public static void SetCancellationTokenSource(this ISDK sdk, CancellationTokenSource cts)
        {
            try
            {
                TokenSource?.Dispose();
                TokenSource = null;
            }
            catch (ObjectDisposedException)
            {
                // Ignore
            }
            TokenSource = cts;
        }

        public static async Task InitiateConnection(this ISDK sdk, ILocation SpecificLocation = null)
        {
            if (sdk.ActiveConnectionInformation != null && SpecificLocation != null)
            {
                _dialog.ShowMessageBox(
                    string.Format(CultureInfo.InvariantCulture,
                        Strings.LocationChangeConfirmation,
                        sdk.ActiveConnectionInformation.Location?.City,
                        sdk.ActiveConnectionInformation.Location?.Country,
                        SpecificLocation.City, 
                        SpecificLocation.Country
                        ),
                    Properties.Strings.Warning,
                    MessageBoxOptions.YesNo, async box =>
                    {
                        if (box.WasSelected(MessageBoxOptions.Yes))
                        {
                            await sdk.Disconnect();
                            await Connect(sdk, SpecificLocation);
                        }
                        else
                        {
                            return;
                        }
                    });
            }
            else
            {        
                await Connect(sdk, SpecificLocation);
            }
        }

        public static async Task Reconnect(this ISDK sdk, bool lastAttempt)
        {
            Log.Information("Reconnecting...");
            await Connect(sdk, null, true, lastAttempt);
        }

        private static async Task Connect(ISDK sdk, ILocation SpecificLocation = null, bool reconnect = false, bool lastAttempt = false)
        {
            if (SpecificLocation != null)
            {
                sdk.SetLocation(SpecificLocation);
            }

            try
                {
                List<IConnectionConfiguration> configurations = new List<IConnectionConfiguration>();

                // Order is important for Automatic Protocol feature. It starts with first configuration and then uses the next one as a fallback.
                // Lets stick with the next protocols order for now: WG, OpenVPN, IKEv2.                
                configurations.Add(new WireGuardConnectionConfigurationBuilder()
               .SetBlockUntunneledTraffic(!Properties.Settings.Default.AllowLanInterfaces)
               .EnablePqc(UsePqc)
               .SetDoubleHopSettings(Properties.Settings.Default.IsDoubleHopEnabled, Properties.Settings.Default.EntryLocation, Properties.Settings.Default.SelectedDestination)
               .Build());
                configurations.Add(new RasConnectionConfigurationBuilder().SetConnectionType(NetworkConnectionType.IKEv2).Build());
                configurations.Add(
                    new OpenVpnConnectionConfigurationBuilder()
                        .SetScramble(Properties.Settings.Default.Scramble)
                        .SetDco(UseDco)
                        .SetNetworkProtocol(Properties.Settings.Default.OpenVpnProtocol)
                        .SetDoubleHopSettings(Properties.Settings.Default.IsDoubleHopEnabled, Properties.Settings.Default.EntryLocation, Properties.Settings.Default.SelectedDestination)
                        .Build());

                sdk.SetCancellationTokenSource(new CancellationTokenSource());

                if (SpecificLocation != null)
                {
                    // If specific location is set
                    await Connect(sdk,SpecificLocation, configurations, sdk.GetCancellationTokenSource().Token);
                }
                else
                {
                    // If no specific location set, use whatever was saved to the Settings.
                    if (!string.IsNullOrEmpty(Settings.Default.SelectedCity) && !string.IsNullOrEmpty(Settings.Default.SelectedCountry))
                    {
                        ILocation location = sdk.Locations.FirstOrDefault(x => x.CityCode == Settings.Default.SelectedCity);
                        await Connect(sdk,location, configurations, sdk.GetCancellationTokenSource().Token);
                    }
                    else if (!string.IsNullOrEmpty(Settings.Default.SelectedCountry))
                    {
                        List<ILocation> locations = sdk.Locations.Where(x => x.CountryCode == Settings.Default.SelectedCountry).ToList();
                        await Connect(sdk,null,configurations, sdk.GetCancellationTokenSource().Token, locations);
                    }
                    else
                    {
                        // First() is always Best Available.
                        await Connect(sdk,sdk.Locations.First(), configurations, sdk.GetCancellationTokenSource().Token);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Do nothing. Finally block will handle it.
            }
            catch (TapAdapterException e) when (e.Type == ErrorType.DcoDriverError)
            {
                // Same gate as the generic handler below: auto-reconnect retries must not re-open this prompt every time.
                if (reconnect == false || lastAttempt == true)
                {
                    _dialog.ShowMessageBox(Strings.DcoNotInstalledText, Strings.DcoNotInstalledTitle,
                        MessageBoxOptions.YesNo, async box =>
                        {
                            if (box.WasSelected(MessageBoxOptions.Yes))
                            {
                                await sdk.DcoInstallOrRepair();
                            }
                        });
                }
            }
            catch (TapAdapterException)
            {
                _dialog.ShowMessageBox(Strings.TapNotInstalledText, Strings.TapNotInstalledTitle,
                    MessageBoxOptions.YesNo, async box =>
                    {
                        if (box.WasSelected(MessageBoxOptions.Yes))
                        {
                            await sdk.TapInstallOrRepair();
                        }
                    });
            }
            catch (InvalidDoubleHopConfigurationException e)
            {
                _dialog.ShowMessageBox(e.Message, "Double hop");
            }
            catch (Exception e)
            {
              if (reconnect == false || (reconnect == true && lastAttempt == true))
                {
                    _dialog.ShowMessageBox(e.Message, "VPN Connection Failed");
                }
            }
        }

        private async static Task Connect(ISDK sdk, ILocation location, List<IConnectionConfiguration> configurations, CancellationToken token, List<ILocation> locations = null)
        {
            // If the network connection type is Unspecified, this means that the Automatic Protocol feature is selected.
            if (Properties.Settings.Default.ConnectionProtocol == NetworkConnectionType.Automatic)
            {
                await sdk.Connect(locations ?? new List<ILocation>() { location }, configurations, token);
            }
            else
            {
                // Else, connect to a VPN server using a specific Network connection type.
                var connectionType = configurations.First(x => x.ConnectionType == Properties.Settings.Default.ConnectionProtocol);
                await sdk.Connect(locations ?? new List<ILocation>() { location }, connectionType, token);
            }
            if (location != null && location.Id != BestAvailable)
            {
                // A location is usually a region, but the Dedicated IP screen connects to a single
                // server, and an empty region would otherwise throw here.
                IServer server = location as IServer ?? (location as IChildren<IServer>)?.Children?.FirstOrDefault();

                if (server != null)
                {
                    Properties.Settings.Default.LastSelectedServer = server.ToString();
                    Properties.Settings.Default.Save();
                }
            }
        }

        private static bool CheckDcoSupport()
        {
            try
            {
                return VpnSDK.Private.OpenVpn.Driver.DcoSupport.IsSupported().Item1;
            }
            catch (Exception e)
            {
                // Fail closed: hide DCO rather than break the whole class on a failed OS probe.
                Log.Warning(e, "Could not determine OpenVPN DCO support.");
                return false;
            }
        }

        public static async Task DcoInstallOrRepair(this ISDK sdk)
        {
            try
            {
                Log.Information("Installing OpenVPN DCO driver.");
                DriverInstallResult result = await sdk.InstallDcoDriver();

                switch (result)
                {
                    case DriverInstallResult.Success:
                        Log.Information("DCO driver installed.");
                        _dialog.ShowMessageBox(Strings.DcoDriverSuccess, Strings.DcoInstaller);
                        break;

                    case DriverInstallResult.RebootRequired:
                        Log.Warning("DCO driver installed but requires reboot.");
                        _dialog.ShowMessageBox(Strings.DcoDriverRebootRequired, Strings.DcoInstaller);
                        break;

                    case DriverInstallResult.Failed:
                        Log.Error("DCO driver failed to install.");
                        _dialog.ShowMessageBox(Strings.DcoDriverFail, Strings.DcoInstaller);
                        break;
                }
            }
            catch (Exception e)
            {
                Log.Error(e, "DCO install had an unknown error.");
                _dialog.ShowMessageBox($"{Strings.DcoDriverFail}\r\n{e.Message}", Strings.DcoInstaller);
            }
        }

        public static async Task TapInstallOrRepair(this ISDK sdk)
        {
            try
            {
                Log.Information("Installing OpenVPN TAP Device.");
                DriverInstallResult result = await sdk.InstallTapDriver();

                switch (result)
                {
                    case DriverInstallResult.Success:
                        Log.Information("TAP device installed.");
                        _dialog.ShowMessageBox(Properties.Strings.TapDriverSuccess, Properties.Strings.TapInstaller);
                        break;

                    case DriverInstallResult.RebootRequired:
                        Log.Warning("TAP device installed but requires reboot.");
                        _dialog.ShowMessageBox(Properties.Strings.TabDriverRebootRequired,
                            Properties.Strings.TapInstaller);
                        break;

                    case DriverInstallResult.Failed:
                        Log.Error("TAP device failed to install.");
                        _dialog.ShowMessageBox(Properties.Strings.TapDriverFail, Properties.Strings.TapInstaller);
                        break;
                }
            }
            catch (UnsupportedProtocolException)
            {
                Log.Error("OpenVPN is not a supported protocol.");
                _dialog.ShowMessageBox(Properties.Strings.OpenVpnNotSupportedTapInstall);
            }
            catch (Exception e)
            {
                Log.Error(e, "TAP install had an unknown error.");
                _dialog.ShowMessageBox($"{Localization.GetValue<string>(nameof(Strings.TapDriverFail))}\r\n{e.Message}", Strings.TapInstaller);
            }
        }
    }
}
