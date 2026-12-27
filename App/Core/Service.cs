// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using MouseWithoutBorders.Class;

namespace MouseWithoutBorders.Core;

/// <summary>
/// Desktop-switch callbacks into the optional service mode. Inert unless the user has
/// enabled service mode in Settings; the resident service monitor relaunches missing
/// desktop instances, so these only need to make sure the service itself is running.
/// </summary>
internal static class Service
{
    internal static void StartMouseWithoutBordersService(string desktopToRunMouseWithoutBordersOn = null)
    {
#if PORTABLE_SINGLE_FILE
        try
        {
            if (!Setting.Values.UseService)
            {
                return;
            }

            // A specific non-standard desktop (screen-saver and similar) is passed
            // through as a service start argument; the monitor launches that desktop
            // in addition to winlogon/default. When the service is already running
            // the start request is a no-op and its poll relaunches what is missing.
            string desktop = string.IsNullOrWhiteSpace(desktopToRunMouseWithoutBordersOn)
                || desktopToRunMouseWithoutBordersOn.Equals("winlogon", System.StringComparison.OrdinalIgnoreCase)
                || desktopToRunMouseWithoutBordersOn.Equals("default", System.StringComparison.OrdinalIgnoreCase)
                ? null
                : desktopToRunMouseWithoutBordersOn;
            _ = ServiceMode.TryStartService(desktop);
        }
        catch (System.Exception e)
        {
            Logger.Log(e);
        }
#else
        _ = desktopToRunMouseWithoutBordersOn;
#endif
    }

    internal static void StartServiceAndSendLogoffSignal()
    {
        // After logoff the active session returns to the sign-in screen; make sure the
        // service monitor is running so a winlogon instance exists there.
        StartMouseWithoutBordersService();
    }
}
