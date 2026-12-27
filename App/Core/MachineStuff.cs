// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

using Microsoft.PowerToys.Telemetry;
using MouseWithoutBorders.Class;

// <summary>
//     Machine setup/switching implementation.
// </summary>
// <history>
//     2008 created by Truong Do (ductdo).
//     2009-... modified by Truong Do (TruongDo).
//     2023- Included in PowerToys.
// </history>
namespace MouseWithoutBorders.Core;

internal static class MachineStuff
{
    private static readonly Lock McMatrixLock = new();

    internal const byte MAX_MACHINE = 4;
    private const byte MAX_SOCKET = MAX_MACHINE * 2;
    internal const long HEARTBEAT_TIMEOUT = 1500000; // 30 Mins
    private const int SKIP_PIXELS = 1;
    private const int JUMP_PIXELS = 2;

#pragma warning disable SA1307 // Accessible fields should begin with upper-case letter
    internal static volatile ID desMachineID;
#pragma warning restore SA1307
#pragma warning disable SA1306 // Field should begin with a lower-case letter
    internal static string DesMachineName = string.Empty;
#pragma warning restore SA1306
#pragma warning disable SA1307 // Accessible fields should begin with upper-case letter
    internal static volatile ID newDesMachineID;
    internal static ID newDesMachineIdEx;
    internal static ID dropMachineID;
    internal static long lastJump = Common.GetTick();
    internal static MyRectangle desktopBounds = new();
    internal static MyRectangle primaryScreenBounds = new();
#pragma warning restore SA1307
    private static MachinePool _machinePool;

    internal static MachinePool MachinePool
    {
        get
        {
            _machinePool ??= new MachinePool();
            return _machinePool;
        }
    }

    internal static MyRectangle PrimaryScreenBounds => MachineStuff.primaryScreenBounds;

#pragma warning disable SA1306 // Field should begin with a lower-case letter
    internal static MouseLocation SwitchLocation = new();
#pragma warning restore SA1306

    internal static ID NewDesMachineID
    {
        get => MachineStuff.newDesMachineID;
        set => MachineStuff.newDesMachineID = value;
    }

    internal static MyRectangle DesktopBounds => MachineStuff.desktopBounds;

#if OLD_VERSION
    static bool MoveToMyNeighbourIfNeeded(int x, int y)
    {
        if (Math.Abs(x) > 10) LastX = x;
        if (Math.Abs(y) > 10) LastY = y;
        if (GetTick() - lastJump < 500 || desMachineID == IP.ALL) return false;
        if (desMachineID == machineID)
        {
            if (x < desktopBounds.Left + skipPixels) return MoveLeft(x, y, x - desktopBounds.Left, 0);
        }
        else
        {
            if (x < primaryScreenBounds.Left + skipPixels)
            {
                if (MoveLeft(x, y, x - primaryScreenBounds.Left, 0))
                {
                    return true;
                }
                else
                {
                    if (desktopBounds.Left < primaryScreenBounds.Left)
                    {
                        RequestedX_Ex = primaryScreenBounds.Left;
                        RequestedY_Ex = y;
                        return true;
                    }
                }
            }
        }

        if (desMachineID == machineID)
        {
            if (x > desktopBounds.Right - skipPixels) return MoveRight(x, y, x - desktopBounds.Right, 0);
        }
        else
        {
            if (x > primaryScreenBounds.Right - skipPixels)
            {
                if (MoveRight(x, y, x - primaryScreenBounds.Right, 0))
                {
                    return true;
                }
                else
                {
                    if (desktopBounds.Right > primaryScreenBounds.Right)
                    {
                        RequestedX_Ex = primaryScreenBounds.Right;
                        RequestedY_Ex = y;
                        return true;
                    }
                }
            }
        }

        if (desMachineID == machineID)
        {
            if (y < desktopBounds.Top + skipPixels) return MoveUp(x, y, 0, y - desktopBounds.Top);
        }
        else
        {
            if (y < primaryScreenBounds.Top + skipPixels)
            {
                if (MoveUp(x, y, 0, y - primaryScreenBounds.Top))
                {
                    return true;
                }
                else
                {
                    if (desktopBounds.Top < primaryScreenBounds.Top)
                    {
                        RequestedX_Ex = x;
                        RequestedY_Ex = primaryScreenBounds.Top;
                        return true;
                    }
                }
            }
        }

        if (desMachineID == machineID)
        {
            if (y > desktopBounds.Bottom - skipPixels) return MoveDown(x, y, 0, y - desktopBounds.Bottom);
        }
        else
        {
            if (y > primaryScreenBounds.Bottom - skipPixels)
            {
                if (MoveDown(x, y, 0, y - primaryScreenBounds.Bottom))
                {
                    return true;
                }
                else
                {
                    if (desktopBounds.Bottom > primaryScreenBounds.Bottom)
                    {
                        RequestedX_Ex = x;
                        RequestedY_Ex = primaryScreenBounds.Bottom;
                        return true;
                    }
                }
            }
        }

        return false;
    }
#else

    private static Point ConvertToUniversalValue(Point p, MyRectangle r)
    {
        if (!p.IsEmpty)
        {
            p.X = (p.X - r.Left) * 65535 / (r.Right - r.Left);
            p.Y = (p.Y - r.Top) * 65535 / (r.Bottom - r.Top);
        }

        return p;
    }

    /* Let's say we have 3 machines A, B, and C. A is the controller machine.
     * (x, y) is the current Mouse position in pixel.
     * If Setting.Values.MoveMouseRelatively then (x, y) can be from any machine having the value bounded by desktopBounds (can be negative)
     * Else (x, y) is from the controller machine which is bounded by ONLY primaryScreenBounds (>=0);
     *
     * The return point is from 0 to 65535 which is then mapped to the desktop of the new controlled machine by the SendInput method.
     *  Let's say user is switching from machine B to machine C:
     *      If Setting.Values.MoveMouseRelatively the this method is called by B and the return point is calculated by B and sent back to A, A will use it to move Mouse to the right position when switching to C.
     *      Else this method is called by A and the return point is calculated by A.
     * */

    internal static Point MoveToMyNeighbourIfNeeded(int x, int y, ID desMachineID)
    {
        newDesMachineIdEx = desMachineID;

        if (Math.Abs(x) > 10)
        {
            Common.LastX = x;
        }

        if (Math.Abs(y) > 10)
        {
            Common.LastY = y;
        }

        if ((Common.GetTick() - lastJump < 100) || desMachineID == ID.ALL)
        {
            return Point.Empty;
        }

        if (Setting.Values.BlockMouseAtCorners)
        {
            lock (WinAPI.SensitivePoints)
            {
                foreach (Point p in WinAPI.SensitivePoints)
                {
                    if (Math.Abs(p.X - x) < 100 && Math.Abs(p.Y - y) < 100)
                    {
                        return Point.Empty;
                    }
                }
            }
        }

        /* If Mouse is moving in the controller machine and this method is called by the controller machine.
         * Or if Mouse is moving in the controlled machine and this method is called by the controlled machine and Setting.Values.MoveMouseRelative.
         * */
        if (desMachineID == Common.MachineID)
        {
            if (x < desktopBounds.Left + SKIP_PIXELS)
            {
                return MoveLeft(x, y);
            }
            else if (x >= desktopBounds.Right - SKIP_PIXELS)
            {
                return MoveRight(x, y);
            }
            else if (y < desktopBounds.Top + SKIP_PIXELS)
            {
                return MoveUp(x, y);
            }
            else if (y >= desktopBounds.Bottom - SKIP_PIXELS)
            {
                return MoveDown(x, y);
            }
        }

        /* If Mouse is moving in the controlled machine and this method is called by the controller machine and !Setting.Values.MoveMouseRelative.
         * Mouse location is scaled from the primary screen bound of the controller machine regardless of how many monitors the controlled machine may have.
         * */
        else
        {
            if (x < primaryScreenBounds.Left + SKIP_PIXELS)
            {
                return MoveLeft(x, y);
            }
            else if (x >= primaryScreenBounds.Right - SKIP_PIXELS)
            {
                return MoveRight(x, y);
            }
            else if (y < primaryScreenBounds.Top + SKIP_PIXELS)
            {
                return MoveUp(x, y);
            }
            else if (y >= primaryScreenBounds.Bottom - SKIP_PIXELS)
            {
                return MoveDown(x, y);
            }
        }

        return Point.Empty;
    }

#endif

    [SuppressMessage("Microsoft.Maintainability", "CA1502:AvoidExcessiveComplexity", Justification = "Dotnet port with style preservation")]
    private static Point MoveRight(int x, int y)
    {
        string[] mc = LiveMachineMatrix;
        if (mc == null)
        {
            return Point.Empty;
        }

        bool oneRow = Setting.Values.MatrixOneRow;

        string currentMachine = NameFromID(desMachineID);
        if (currentMachine == null)
        {
            return Point.Empty;
        }

        ID newID;
        if (oneRow)
        {
            bool found = false;
            for (int i = 0; i < MAX_MACHINE; i++)
            {
                if (currentMachine.Trim().Equals(mc[i], StringComparison.OrdinalIgnoreCase))
                {
                    for (int j = i; j < MAX_MACHINE - 1; j++)
                    {
                        if (mc[j + 1] != null && mc[j + 1].Length > 0)
                        {
                            if ((newID = IdFromName(mc[j + 1])) > 0)
                            {
                                newDesMachineIdEx = newID;
                                found = true;
                                break;
                            }
                        }
                    }

                    if (!found && Setting.Values.MatrixCircle)
                    {
                        for (int j = 0; j < i; j++)
                        {
                            if (mc[j] != null && mc[j].Length > 0)
                            {
                                if ((newID = IdFromName(mc[j])) > 0)
                                {
                                    newDesMachineIdEx = newID;
                                    break;
                                }
                            }
                        }
                    }

                    break;
                }
            }
        }
        else
        {
            if (currentMachine.Trim().Equals(mc[0], StringComparison.OrdinalIgnoreCase) && (mc[1] != null)
                && (mc[1].Length > 0))
            {
                if ((newID = IdFromName(mc[1])) > 0)
                {
                    newDesMachineIdEx = newID;
                }
            }
            else if (currentMachine.Trim().Equals(mc[2], StringComparison.OrdinalIgnoreCase) && (mc[3] != null)
                && (mc[3].Length > 0))
            {
                if ((newID = IdFromName(mc[3])) > 0)
                {
                    newDesMachineIdEx = newID;
                }
            }
            else if (Setting.Values.MatrixCircle && currentMachine.Trim().Equals(mc[1], StringComparison.OrdinalIgnoreCase) && (mc[0] != null)
                && (mc[0].Length > 0))
            {
                if ((newID = IdFromName(mc[0])) > 0)
                {
                    newDesMachineIdEx = newID;
                }
            }
            else if (Setting.Values.MatrixCircle && currentMachine.Trim().Equals(mc[3], StringComparison.OrdinalIgnoreCase) && (mc[2] != null)
                && (mc[2].Length > 0))
            {
                if ((newID = IdFromName(mc[2])) > 0)
                {
                    newDesMachineIdEx = newID;
                }
            }
        }

        // THIS LOGIC IS THE SAME FOR Move*(int x, int y) METHODS.
        if (newDesMachineIdEx != desMachineID)
        {
            Logger.LogDebug("Move Right");

            if (!Setting.Values.MoveMouseRelatively)
            {
                if (newDesMachineIdEx == Common.MachineID)
                {
                    /* Switching back to the controller machine, we need to scale up to the desktopBounds from primaryScreenBounds (sine !Setting.Values.MoveMouseRelatively).
                     * primaryScreenBounds => 65535 => desktopBounds, so that the Mouse position is mapped to the right position when the controller machine has multiple monitors.
                     * */
                    return ConvertToUniversalValue(new Point(primaryScreenBounds.Left + JUMP_PIXELS, y), primaryScreenBounds);
                }
                else
                {
                    if (desMachineID == Common.MachineID)
                    {
                        /* Switching FROM the controller machine, since Mouse was not bounded/locked to the primary screen,
                         * Mouse position can just be mapped from desktopBounds to desktopBounds
                         * desktopBounds => 65535 => desktopBounds.
                         * */
                        return ConvertToUniversalValue(new Point(desktopBounds.Left + JUMP_PIXELS, y), desktopBounds);
                    }
                    else
                    {
                        /* Switching between two machines where non of them is the controller machine.
                         * Since the current Mouse position is "mapped" from the primary monitor of the controller machine,
                         * new Mouse position for the new controlled machine needs to be calculated from this as well.
                         * primaryScreenBounds => 65535 => desktopBounds
                         * */
                        return ConvertToUniversalValue(new Point(primaryScreenBounds.Left + JUMP_PIXELS, y), primaryScreenBounds);
                    }
                }
            }
            else
            {
                /* In the case where Mouse is moved relatively, Mouse position is simply mapped from desktopBounds to desktopBounds.
                 * desktopBounds => 65535 => desktopBounds.
                 * */
                return ConvertToUniversalValue(new Point(desktopBounds.Left + JUMP_PIXELS, y), desktopBounds);
            }
        }

        return Point.Empty;
    }

    [SuppressMessage("Microsoft.Maintainability", "CA1502:AvoidExcessiveComplexity", Justification = "Dotnet port with style preservation")]
    private static Point MoveLeft(int x, int y)
    {
        string[] mc = LiveMachineMatrix;
        if (mc == null)
        {
            return Point.Empty;
        }

        bool oneRow = Setting.Values.MatrixOneRow;

        string currentMachine = NameFromID(desMachineID);
        if (currentMachine == null)
        {
            return Point.Empty;
        }

        ID newID;
        if (oneRow)
        {
            bool found = false;
            for (int i = MAX_MACHINE - 1; i >= 0; i--)
            {
                if (currentMachine.Trim().Equals(mc[i], StringComparison.OrdinalIgnoreCase))
                {
                    for (int j = i; j > 0; j--)
                    {
                        if (mc[j - 1] != null && mc[j - 1].Length > 0)
                        {
                            if ((newID = IdFromName(mc[j - 1])) != ID.NONE)
                            {
                                newDesMachineIdEx = newID;
                                found = true;
                                break;
                            }
                        }
                    }

                    if (!found && Setting.Values.MatrixCircle)
                    {
                        for (int j = MAX_MACHINE - 1; j > i; j--)
                        {
                            if (mc[j] != null && mc[j].Length > 0)
                            {
                                if ((newID = IdFromName(mc[j])) != ID.NONE)
                                {
                                    newDesMachineIdEx = newID;
                                    break;
                                }
                            }
                        }
                    }

                    break;
                }
            }
        }
        else
        {
            if (currentMachine.Trim().Equals(mc[1], StringComparison.OrdinalIgnoreCase) && (mc[0] != null)
                && (mc[0].Length > 0))
            {
                if ((newID = IdFromName(mc[0])) != ID.NONE)
                {
                    newDesMachineIdEx = newID;
                }
            }
            else if (currentMachine.Trim().Equals(mc[3], StringComparison.OrdinalIgnoreCase) && (mc[2] != null)
                && (mc[2].Length > 0))
            {
                if ((newID = IdFromName(mc[2])) != ID.NONE)
                {
                    newDesMachineIdEx = newID;
                }
            }
            else if (Setting.Values.MatrixCircle && currentMachine.Trim().Equals(mc[0], StringComparison.OrdinalIgnoreCase) && (mc[1] != null)
                && (mc[1].Length > 0))
            {
                if ((newID = IdFromName(mc[1])) != ID.NONE)
                {
                    newDesMachineIdEx = newID;
                }
            }
            else if (Setting.Values.MatrixCircle && currentMachine.Trim().Equals(mc[2], StringComparison.OrdinalIgnoreCase) && (mc[3] != null)
                && (mc[3].Length > 0))
            {
                if ((newID = IdFromName(mc[3])) != ID.NONE)
                {
                    newDesMachineIdEx = newID;
                }
            }
        }

        if (newDesMachineIdEx != desMachineID)
        {
            Logger.LogDebug("Move Left");

            return !Setting.Values.MoveMouseRelatively
                ? newDesMachineIdEx == Common.MachineID
                    ? ConvertToUniversalValue(new Point(primaryScreenBounds.Right - JUMP_PIXELS, y), primaryScreenBounds)
                    : desMachineID == Common.MachineID
                        ? ConvertToUniversalValue(new Point(desktopBounds.Right - JUMP_PIXELS, y), desktopBounds)
                        : ConvertToUniversalValue(new Point(primaryScreenBounds.Right - JUMP_PIXELS, y), primaryScreenBounds)
                : ConvertToUniversalValue(new Point(desktopBounds.Right - JUMP_PIXELS, y), desktopBounds);
        }

        return Point.Empty;
    }

    private static Point MoveUp(int x, int y)
    {
        if (Setting.Values.MatrixOneRow)
        {
            return Point.Empty;
        }

        string[] mc = LiveMachineMatrix;
        if (mc == null)
        {
            return Point.Empty;
        }

        string currentMachine = NameFromID(desMachineID);
        if (currentMachine == null)
        {
            return Point.Empty;
        }

        ID newID;
        if (currentMachine.Trim().Equals(mc[2], StringComparison.OrdinalIgnoreCase) && (mc[0] != null)
            && (mc[0].Length > 0))
        {
            if ((newID = IdFromName(mc[0])) != ID.NONE)
            {
                newDesMachineIdEx = newID;
            }
        }
        else if (currentMachine.Trim().Equals(mc[3], StringComparison.OrdinalIgnoreCase) && (mc[1] != null)
            && (mc[1].Length > 0))
        {
            if ((newID = IdFromName(mc[1])) != ID.NONE)
            {
                newDesMachineIdEx = newID;
            }
        }
        else if (Setting.Values.MatrixCircle && currentMachine.Trim().Equals(mc[0], StringComparison.OrdinalIgnoreCase) && (mc[2] != null)
            && (mc[2].Length > 0))
        {
            if ((newID = IdFromName(mc[2])) != ID.NONE)
            {
                newDesMachineIdEx = newID;
            }
        }
        else if (Setting.Values.MatrixCircle && currentMachine.Trim().Equals(mc[1], StringComparison.OrdinalIgnoreCase) && (mc[3] != null)
            && (mc[3].Length > 0))
        {
            if ((newID = IdFromName(mc[3])) != ID.NONE)
            {
                newDesMachineIdEx = newID;
            }
        }

        if (newDesMachineIdEx != desMachineID)
        {
            Logger.LogDebug("Move Up");

            return !Setting.Values.MoveMouseRelatively
                ? newDesMachineIdEx == Common.MachineID
                    ? ConvertToUniversalValue(new Point(x, primaryScreenBounds.Bottom - JUMP_PIXELS), primaryScreenBounds)
                    : desMachineID == Common.MachineID
                        ? ConvertToUniversalValue(new Point(x, desktopBounds.Bottom - JUMP_PIXELS), desktopBounds)
                        : ConvertToUniversalValue(new Point(x, primaryScreenBounds.Bottom - JUMP_PIXELS), primaryScreenBounds)
                : ConvertToUniversalValue(new Point(x, desktopBounds.Bottom - JUMP_PIXELS), desktopBounds);
        }

        return Point.Empty;
    }

    private static Point MoveDown(int x, int y)
    {
        if (Setting.Values.MatrixOneRow)
        {
            return Point.Empty;
        }

        string[] mc = LiveMachineMatrix;
        if (mc == null)
        {
            return Point.Empty;
        }

        string currentMachine = NameFromID(desMachineID);
        if (currentMachine == null)
        {
            return Point.Empty;
        }

        ID newID;
        if (currentMachine.Trim().Equals(mc[0], StringComparison.OrdinalIgnoreCase) && (mc[2] != null)
            && (mc[2].Length > 0))
        {
            if ((newID = IdFromName(mc[2])) != ID.NONE)
            {
                newDesMachineIdEx = newID;
            }
        }
        else if (currentMachine.Trim().Equals(mc[1], StringComparison.OrdinalIgnoreCase) && (mc[3] != null)
            && (mc[3].Length > 0))
        {
            if ((newID = IdFromName(mc[3])) != ID.NONE)
            {
                newDesMachineIdEx = newID;
            }
        }

        if (Setting.Values.MatrixCircle && currentMachine.Trim().Equals(mc[2], StringComparison.OrdinalIgnoreCase) && (mc[0] != null)
            && (mc[0].Length > 0))
        {
            if ((newID = IdFromName(mc[0])) != ID.NONE)
            {
                newDesMachineIdEx = newID;
            }
        }
        else if (Setting.Values.MatrixCircle && currentMachine.Trim().Equals(mc[3], StringComparison.OrdinalIgnoreCase) && (mc[1] != null)
            && (mc[1].Length > 0))
        {
            if ((newID = IdFromName(mc[1])) != ID.NONE)
            {
                newDesMachineIdEx = newID;
            }
        }

        if (newDesMachineIdEx != desMachineID)
        {
            Logger.LogDebug("Move Down");

            return !Setting.Values.MoveMouseRelatively
                ? newDesMachineIdEx == Common.MachineID
                    ? ConvertToUniversalValue(new Point(x, primaryScreenBounds.Top + JUMP_PIXELS), primaryScreenBounds)
                    : desMachineID == Common.MachineID
                        ? ConvertToUniversalValue(new Point(x, desktopBounds.Top + JUMP_PIXELS), desktopBounds)
                        : ConvertToUniversalValue(new Point(x, primaryScreenBounds.Top + JUMP_PIXELS), primaryScreenBounds)
                : ConvertToUniversalValue(new Point(x, desktopBounds.Top + JUMP_PIXELS), desktopBounds);
        }

        return Point.Empty;
    }

    internal static bool RemoveDeadMachines(ID ip)
    {
        bool rv = false;

        // Here we are removing a dead machine by IP.
        foreach (MachineInf inf in MachineStuff.MachinePool.ListAllMachines())
        {
            if (inf.Id == ip)
            {
                if (MachinePool.SetMachineDisconnected(inf.Name))
                {
                    rv = true;
                }

                Logger.LogDebug("<><><><><>>><><><<><><><><><><><><><><>><><><><><><><><><><><" + inf.Name);
            }
        }

        return rv;
    }

    internal static void RemoveDeadMachines()
    {
        // list of live/dead machines is now automatically up-to-date
        // if it changed we need to update the UI.
        // for now assume it changed.
        // Common.MachinePool.ResetIPAddressesForDeadMachines();
        // DoSomethingInUIThread(UpdateMenu);
        MachineStuff.UpdateMachinePoolStringSetting();

        // Make sure MachinePool still holds this machine.
        if (MachineStuff.MachinePool.LearnMachine(Common.MachineName))
        {
            _ = MachineStuff.MachinePool.TryUpdateMachineID(Common.MachineName, Common.MachineID, false);
        }
    }

    internal static string AddToMachinePool(DATA package)
    {
        // Log("********** AddToMachinePool called: " + package.src.ToString(CultureInfo.InvariantCulture));

        // There should be no duplicates in machine pool.
        string name = package.MachineName;

        // a few things happening here:
        // 1) find a matching machine (by name)
        // 2) update its ID and time
        // 3) logging
        // 4) updating some variables - desMachineID/newDesMachineID
        // 5) return the matched name (trimmed) - only in the event of a match
        if (MachineStuff.MachinePool.TryFindMachineByName(name, out MachineInf machineInfo))
        {
            _ = MachineStuff.MachinePool.TryUpdateMachineID(machineInfo.Name, machineInfo.Id, true);

            _ = MachineStuff.MachinePool.TryUpdateMachineID(machineInfo.Name, package.Src, true);

            if (machineInfo.Name.Equals(DesMachineName, StringComparison.OrdinalIgnoreCase))
            {
                Logger.LogDebug("AddToMachinePool: Des ID updated: " + Common.DesMachineID.ToString() + "/" + package.Src.ToString());
                newDesMachineID = desMachineID = package.Src;
            }

            return machineInfo.Name;
        }
        else
        {
            if (MachineStuff.MachinePool.LearnMachine(name))
            {
                _ = MachineStuff.MachinePool.TryUpdateMachineID(name, package.Src, true);
            }
            else
            {
                Logger.LogDebug("AddToMachinePool: could not add a new machine: " + name);
                return "The 5th machine";
            }
        }

        // if (machineCount != saved)
        {
            // DoSomethingInUIThread(UpdateMenu);
            MachineStuff.UpdateMachinePoolStringSetting();
        }

        // NOTE(yuyoyuppe): automatically active "bidirectional" control between the machines.
        string[] st = new string[MachineStuff.MAX_MACHINE];
        Array.Fill(st, string.Empty);
        var machines = MachineStuff.MachinePool.ListAllMachines();
        for (int i = 0; i < machines.Count; ++i)
        {
            if (machines[i].Id != ID.NONE && machines[i].Id != ID.ALL)
            {
                st[i] = machines[i].Name;
            }
        }

        MachineStuff.MachineMatrix = st;
        Common.ReopenSockets(true);
        MachineStuff.SendMachineMatrix();

        Logger.LogDebug("Machine added: " + name + "/" + package.Src.ToString());
        UpdateClientSockets("AddToMachinePool");
        return name;
    }

    internal static void UpdateClientSockets(string logHeader)
    {
        Logger.LogDebug("UpdateClientSockets: " + logHeader);
        Common.Sk?.UpdateTCPClients();
    }

    private static SettingsForm settings;

    internal static SettingsForm Settings
    {
        get => MachineStuff.settings;
        set => MachineStuff.settings = value;
    }

    internal static void ShowSetupForm(bool reopenSockets = false)
    {
        Logger.LogDebug("========== BEGIN THE SETUP EXPERIENCE ==========", true);
        Setting.Values.MyKey = Encryption.MyKey = Encryption.CreateRandomKey();
        Encryption.GeneratedKey = true;

        if (Process.GetCurrentProcess().SessionId != NativeMethods.WTSGetActiveConsoleSessionId())
        {
            Logger.Log("Not physical console session.");
            _ = MessageBox.Show(
                UiLanguage.Text("Please run the program in the physical console session.\r\nThe program does not work in a remote desktop or virtual machine session."),
                Application.ProductName,
                MessageBoxButtons.OK,
                MessageBoxIcon.Stop);
            return;
        }

        if (settings == null)
        {
            settings = new SettingsForm();
            settings.Show();
        }
        else
        {
            settings.Close();
            Common.MMSleep(0.3);
            settings = new SettingsForm();
            settings.Show();
        }

        if (reopenSockets)
        {
            Common.ReopenSockets(true);
        }
    }

    internal static void CloseSetupForm()
    {
        if (settings != null)
        {
            settings.Close();
            settings = null;
        }
    }

    internal static void ShowMachineMatrix()
    {
        if (!Setting.Values.ShowOriginalUI)
        {
            return;
        }

#if PORTABLE_SINGLE_FILE
        // Tray commands still arrive while a confirmation runs its modal loop.
        if (TransferCenter.ConfirmationActive)
        {
            TransferCenter.ActivateConfirmation();
            return;
        }
#endif

        if (Process.GetCurrentProcess().SessionId != NativeMethods.WTSGetActiveConsoleSessionId())
        {
            Common.ShowToolTip(UiLanguage.Format("{0} cannot be used in a remote desktop or virtual machine session.", Application.ProductName), 5000);
        }

#if NEW_SETTINGS_FORM
        Common.ShowSetupForm();
#else
        bool useLegacySetupExperience = Setting.Values.FirstRun && !Common.AtLeastOneSocketConnected();
#if STANDALONE
        // The standalone first-launch dialog already explains installation and
        // preferences. Power users can configure the generated key and machine
        // names directly in the classic matrix without a second, legacy wizard.
        useLegacySetupExperience = false;
#endif

        if (useLegacySetupExperience)
        {
            MachineStuff.ShowSetupForm();
        }
        else
        {
            PowerToysTelemetry.Log.WriteEvent(new MouseWithoutBorders.Telemetry.MouseWithoutBordersOldUIOpenedEvent());

            if (Common.MatrixForm == null)
            {
                Common.MatrixForm = new FrmMatrix();
                Common.MatrixForm.Show();

                if (Common.MainForm != null)
                {
                    Common.MainForm.NotifyIcon.Visible = Setting.Values.ShowOriginalUI;
                }
            }
            else
            {
                Common.MatrixForm.WindowState = FormWindowState.Normal;
                Common.MatrixForm.Activate();
            }
        }
#endif
    }

    private static string[] mcMatrix;

    internal static bool ValidTileName(string name) =>
        name != null && !name.Contains(',') && !name.Any(char.IsControl);

    internal static string[] MachineMatrix
    {
        get
        {
            lock (McMatrixLock)
            {
                if (mcMatrix == null)
                {
                    var saved = Setting.Values.MachineLayout;
                    mcMatrix = Enumerable.Repeat(string.Empty, MAX_MACHINE).ToArray();
                    if (saved.Length <= MAX_MACHINE && saved.All(ValidTileName))
                    {
                        Array.Copy(saved, mcMatrix, saved.Length);
                    }
                }

                return mcMatrix;
            }
        }

        set
        {
            lock (McMatrixLock)
            {
                if (value == null)
                {
                    mcMatrix = null; // Force read from registry next time.
                    return;
                }
                else
                {
                    if (value.Length != MAX_MACHINE || !value.All(ValidTileName))
                    {
                        Logger.Log("Ignored an invalid machine layout.");
                        return;
                    }

                    Setting.Values.MachineLayout = value;
                    mcMatrix = value;
                }
            }

            Common.DoSomethingInUIThread(() =>
            {
                Common.MainForm.ChangeIcon(-1);
                Common.MainForm.UpdateNotifyIcon();
            });
        }
    }

    private static string[] LiveMachineMatrix
    {
        get
        {
            bool twoRow = !Setting.Values.MatrixOneRow;
            string[] connectedMachines = twoRow ? MachineMatrix : MachineMatrix.Select(m => Common.IsConnectedTo(IdFromName(m)) ? m : string.Empty).ToArray();
            Logger.LogDebug($"Matrix: {string.Join(",", MachineMatrix)}, Connected: {string.Join(",", connectedMachines)}");

            return connectedMachines;
        }
    }

    internal static void UpdateMachinePoolStringSetting()
    {
        Setting.Values.MachinePoolString = MachineStuff.MachinePool.SerializedAsString();
    }

    internal static void SendMachineMatrix()
    {
        if (MachineMatrix == null)
        {
            return;
        }

        DATA package = new();

        for (int i = 0; i < MachineMatrix.Length; i++)
        {
            package.MachineName = MachineMatrix[i];

            package.Type = PackageType.Matrix
                | (Setting.Values.MatrixCircle ? PackageType.MatrixSwapFlag : 0)
                | (Setting.Values.MatrixOneRow ? 0 : PackageType.MatrixTwoRowFlag);

            package.Src = (ID)(i + 1);
            package.Des = ID.ALL;

            Common.SkSend(package, null, false);

            Logger.LogDebug($"matrixIncludedMachine sent: [{i + 1}]:[{MachineMatrix[i]}]");
        }
    }

    internal static void UpdateMachineMatrix(DATA package)
    {
        uint i = (uint)package.Src;
        string matrixIncludedMachine = package.MachineName;

        if (i is > 0 and <= MAX_MACHINE && ValidTileName(matrixIncludedMachine))
        {
            Logger.LogDebug($"matrixIncludedMachine: [{i}]:[{matrixIncludedMachine}]");

            MachineMatrix[i - 1] = matrixIncludedMachine;

            if (i == MAX_MACHINE)
            {
                Setting.Values.MatrixCircle = (package.Type & PackageType.MatrixSwapFlag) == PackageType.MatrixSwapFlag;
                Setting.Values.MatrixOneRow = !((package.Type & PackageType.MatrixTwoRowFlag) == PackageType.MatrixTwoRowFlag);
                MachineMatrix = MachineMatrix; // Save

                InitAndCleanup.ReopenSocketDueToReadError = true;

                UpdateClientSockets("UpdateMachineMatrix");

                Setting.Values.Changed = true;
            }
        }
        else
        {
            Logger.LogDebug("Invalid machine Matrix package!");
        }
    }

    internal static bool SwitchToMachine(string name, bool byShortcut = false)
    {
        ID id = string.Equals(name, Common.MachineName, StringComparison.OrdinalIgnoreCase)
            ? Common.MachineID : MachinePool.ResolveID(name);
        if (!Event.CanSelect(id, Common.MachineID, EmergencyReturn.CanSwitch, Common.IsConnectedTo)) return false;

        ID previous = Common.DesMachineID;
        if (previous == id && NewDesMachineID == id) return true;
        if (byShortcut) InitAndCleanup.ReleaseAllKeys();
        if (previous != id) ReleasePreviousInput(previous);
        if (id != Common.MachineID) DragDrop.CancelPendingReturn();
        NewDesMachineID = id;
        Event.CompleteSwitch(previous, id, handoff: byShortcut);
        SwitchLocation.X = Event.XY_BY_PIXEL + primaryScreenBounds.Left + ((primaryScreenBounds.Right - primaryScreenBounds.Left) / 2);
        SwitchLocation.Y = Event.XY_BY_PIXEL + primaryScreenBounds.Top + ((primaryScreenBounds.Bottom - primaryScreenBounds.Top) / 2);
        SwitchLocation.ResetCount();
        Common.UpdateMultipleModeIconAndMenu();
        Common.HideMouseCursor(false);
        _ = Common.EvSwitch.Set();
        return true;
    }

    internal static void ReleasePreviousInput(ID previous)
    {
        if (previous == ID.NONE || previous == Common.MachineID) return;
        var links = Common.Sk?.Hub.Active;
        if (links == null) return;
        foreach (var link in links)
        {
            // A peer removed from the matrix may still have keys down.
            if (previous == ID.ALL || link.Peer == previous) link.ReleaseInput();
        }
    }

    internal static void SwitchToMultipleMode(bool multipleMode, bool centerScreen)
    {
        ID next = multipleMode ? ID.ALL : Common.MachineID;
        if (multipleMode)
        {
            PowerToysTelemetry.Log.WriteEvent(new MouseWithoutBorders.Telemetry.MouseWithoutBordersMultipleModeEvent());
        }

        ID previous = Common.DesMachineID;
        if (multipleMode) DragDrop.CancelPendingReturn();
        NewDesMachineID = Common.DesMachineID = next;
        SwitchLocation.Count = 0;
        if (previous != next) ReleasePreviousInput(previous);
        if (centerScreen)
        {
            Common.MoveMouseToCenter();
        }

        InitAndCleanup.ReleaseAllKeys();
        Common.UpdateMultipleModeIconAndMenu();
    }

    // Single-instance guard: a named mutex scoped to desktop + session,
    // held for the process lifetime. This replaces the old window-title
    // probe (FindWindow by caption), which any window could spoof or
    // squat, which broke when the title changed for a restart handover,
    // and which could not see an instance whose form had not appeared yet.
    private static Mutex oneInstanceMutex;
    private static bool oneInstanceMutexHeld;

    internal const int OneInstanceWaitMilliseconds = 3000;

    // How long a claiming instance that acquired the (new) mutex but can
    // still see a peer process waits for that peer to disappear before
    // concluding it is a genuine second instance. The peer is either an
    // older copy that predates the mutex (its only guards were a
    // versioned event name and the window title, so acquiring the new
    // mutex proves nothing about it) or the predecessor in a restart
    // handover, which started this replacement and is still exiting.
    // The handover predecessor needs the wait; the established old copy
    // simply delays this copy's exit by the same window.
    internal const int OneInstancePeerWaitMilliseconds = 10_000;
    internal const int OneInstancePeerPollMilliseconds = 250;

    // Pure peer-wait decision for tests: keep waiting only while a peer
    // is present and the handover window has not elapsed.
    internal static bool ShouldKeepWaitingForPeerToDisappear(
        bool peerRunning, long elapsedMilliseconds) =>
        peerRunning && elapsedMilliseconds < OneInstancePeerWaitMilliseconds;

    internal static string OneInstanceMutexName(string desktop, int sessionId) =>
        // No version in the name: an old and a new copy on the same
        // desktop/session must still see each other as one instance.
        $@"Global\{Application.ProductName}-"
        + (string.IsNullOrWhiteSpace(desktop) ? "default" : desktop.Trim())
        + $"-{sessionId}-mutex";

    // The service-mode handover poll (interactive copy waiting for the
    // service-launched instance to appear) must only probe: claiming the
    // mutex there would make the service instance see a "second instance"
    // and exit, and the poller would never observe it. A service-launched
    // instance carries a desktop argument and claims like a normal copy.
    // The one-instance event name, like the mutex name, carries no
    // version: a versioned name let an old and a new copy each create
    // "their" event and run side by side on the same desktop/session.
    internal static string OneInstanceEventName(string desktop, int sessionId) =>
        $@"Global\{Application.ProductName}-"
        + (string.IsNullOrWhiteSpace(desktop) ? "default" : desktop.Trim())
        + $"-{sessionId}";

    internal static bool IsProbeOnlyInstanceCheck(bool sendMessage, bool hasDesktopArgument) =>
        !sendMessage && !hasDesktopArgument;

    // Pure second-instance decision for a held mutex (tests). The named
    // object's owner is its creator, not its current holder: a squatter
    // can open the predictable Global name while a legitimate copy holds
    // it (or after that copy created it), wait for the legitimate copy
    // to exit, then acquire the hold itself. The owner SID still reads
    // SYSTEM/administrator/this user, so trusting it would let an
    // ordinary process suppress the SYSTEM winlogon instance and leave
    // the lock screen uncovered. Owner trust is therefore deliberately
    // not evidence; exactly like the event path in
    // AssertOneInstancePerDesktopSession, only a verified peer process
    // on this desktop makes this copy the second instance. With no
    // peer, fail open and run (without the guard) rather than exit.
    internal static bool IsSecondInstanceWhenMutexHeld(
        bool peerRunning, bool ownerTrusted)
    {
        _ = ownerTrusted; // Creator, not holder: never evidence (above).
        return peerRunning;
    }

    internal static bool HasDesktopArgument(string[] args) =>
        args != null && args.Length > 1 && !string.IsNullOrWhiteSpace(args[1])
        && !args[1].Trim().StartsWith("--", StringComparison.Ordinal);

    // Helper/service/maintenance invocations share the executable and
    // session but are not desktop instances.
    internal static bool IsAuxiliaryInvocation(string[] arguments)
    {
        if (arguments == null) return false;
        foreach (string argument in arguments)
        {
            if (argument == null) continue;
            string value = argument.Trim();
            if (value.Equals("--mwb-clipboard-helper", StringComparison.OrdinalIgnoreCase)
                || value.Equals("--mwb-launch-installed", StringComparison.OrdinalIgnoreCase)
                || value.Equals("--service", StringComparison.OrdinalIgnoreCase)
                || value.Equals("--install-service", StringComparison.OrdinalIgnoreCase)
                || value.Equals("--uninstall-service", StringComparison.OrdinalIgnoreCase)
                || value.Equals("--start-service", StringComparison.OrdinalIgnoreCase)
                || value.Equals("--stop-service", StringComparison.OrdinalIgnoreCase)
                || value.Equals("--service-status", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    // Verified-peer decision (pure for tests). A command line alone is
    // forgeable by any interactive user: running
    // "exe winlogon --prefs <ours>" on the default desktop used to count
    // as a peer on winlogon and could suppress the genuine SYSTEM
    // winlogon instance, leaving the sign-in/lock screen uncovered.
    // A peer therefore also needs a token that could legitimately serve
    // the desktop it claims: a non-default desktop (winlogon,
    // Screen-saver, any service-launched desktop) is served only by a
    // LocalSystem instance, while the default desktop may be served by
    // the SYSTEM instance or by this user's own interactive copy --
    // never by another user's copy. An unreadable token
    // (<paramref name="peerTokenSid"/> null/empty) verifies nothing.
    // The peer must also be running on this instance's preferences: its
    // effective --prefs value (first occurrence wins, exactly as the
    // entry point reads it; no usable --prefs means the default prefs
    // file beside the executable) must equal
    // <paramref name="ownPrefsPath"/>, so another portable copy with its
    // own preferences is not a peer of this one.
    internal static bool IsVerifiedPeerInstance(
        string[] arguments, string desktop, string executablePath,
        string ownPrefsPath, string defaultPrefsPath,
        string peerTokenSid, string currentUserSid)
    {
        if (arguments == null || arguments.Length == 0
            || string.IsNullOrWhiteSpace(executablePath)
            || string.IsNullOrWhiteSpace(ownPrefsPath)
            || !ServiceMode.PathsEqual(arguments[0], executablePath)
            || IsAuxiliaryInvocation(arguments))
        {
            return false;
        }

        string ownDesktop = string.IsNullOrWhiteSpace(desktop)
            ? "default"
            : desktop.Trim();
        string peerDesktop = arguments.Length > 1
            && !string.IsNullOrWhiteSpace(arguments[1])
            && !arguments[1].Trim().StartsWith("--", StringComparison.Ordinal)
            ? arguments[1].Trim()
            : "default";
        if (!peerDesktop.Equals(ownDesktop, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string peerPrefsPath = ServiceMode.TryGetArgumentValue(
                arguments, ServiceMode.PrefsArgument, out string namedPrefs)
            ? namedPrefs
            : defaultPrefsPath;
        if (string.IsNullOrWhiteSpace(peerPrefsPath)
            || !ServiceMode.PathsEqual(peerPrefsPath, ownPrefsPath))
        {
            return false;
        }

        string peerSid = peerTokenSid?.Trim();
        if (string.Equals(peerSid, ServiceMode.SystemSid, StringComparison.Ordinal))
        {
            return true;
        }

        // Only the default desktop may be served by a non-SYSTEM copy,
        // and only by this user's own interactive copy.
        return ownDesktop.Equals("default", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(currentUserSid)
            && string.Equals(
                peerSid, currentUserSid.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    internal static bool CheckSecondInstance(bool sendMessage = false)
    {
        try
        {
            if (oneInstanceMutexHeld)
            {
                return false;
            }

            string desktop = WinAPI.GetMyDesktop();
            string mutexName = OneInstanceMutexName(desktop, Process.GetCurrentProcess().SessionId);
            bool probeOnly = IsProbeOnlyInstanceCheck(
                sendMessage, HasDesktopArgument(Environment.GetCommandLineArgs()));

            Mutex mutex;
            if (probeOnly)
            {
                // Never create the name while probing: creating and briefly
                // holding it could make the instance we are waiting for
                // conclude that it is the second instance and exit.
                if (!Mutex.TryOpenExisting(mutexName, out mutex))
                {
                    return false;
                }
            }
            else
            {
                mutex = Common.CreateGlobalMutex(mutexName, out _);
                if (mutex == null)
                {
                    // Name squatted with a restrictive ACL: fall back to
                    // verifying an actual peer process, not a window title.
                    return HasPeerInstanceOnDesktop(desktop);
                }
            }

            bool acquired;
            try
            {
                // A claiming instance waits briefly so a restart handover
                // (old process started the replacement, then exits) can
                // release the mutex instead of the replacement exiting.
                acquired = mutex.WaitOne(probeOnly ? 0 : OneInstanceWaitMilliseconds);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }
            catch (Exception e) when (e is ObjectDisposedException
                or UnauthorizedAccessException or System.IO.IOException)
            {
                Logger.Log("Single-instance mutex could not be waited on: " + e.Message);
                mutex.Dispose();
                return HasPeerInstanceOnDesktop(desktop);
            }

            if (acquired)
            {
                if (probeOnly)
                {
                    // Probing must still see an older copy that predates
                    // the mutex: acquiring the new name proves nothing
                    // while a peer process is on this desktop.
                    bool peerPresent = HasPeerInstanceOnDesktop(desktop);
                    mutex.ReleaseMutex();
                    mutex.Dispose();
                    return peerPresent;
                }

                // Upgrade coexistence: an older copy on this desktop has
                // no mutex to contend for, so acquiring the new name
                // does not prove this is the only instance. A peer that
                // is still present after the handover wait means this
                // copy is the second instance: release the mutex again
                // (the old copy must not be locked out of a later
                // restart by a name this copy briefly held) and exit.
                // A peer that disappears inside the window was the
                // restart predecessor finishing its exit.
                if (WaitForPeerInstanceToDisappear(desktop))
                {
                    Logger.Log("A peer instance is already running on this "
                        + "desktop (older version without the single-instance "
                        + "mutex?); treating this copy as the second instance.");
                    try { mutex.ReleaseMutex(); }
                    catch (ApplicationException) { /* Process exit releases it. */ }
                    mutex.Dispose();
                    return true;
                }

                oneInstanceMutex = mutex;
                oneInstanceMutexHeld = true;
                return false;
            }

            // Held by somebody. That is a genuine second instance only
            // when a peer copy is actually running on this desktop. The
            // owner SID is the object's creator, not its current holder
            // (see IsSecondInstanceWhenMutexHeld), so even a trusted
            // owner proves nothing: a squatter that acquired the hold
            // after a legitimate SYSTEM/user copy created the name must
            // not make this instance -- in particular the SYSTEM
            // winlogon instance -- exit and leave the desktop uncovered.
            bool peerRunning = HasPeerInstanceOnDesktop(desktop);
            bool ownerTrusted = Common.IsTrustedNamedObjectOwner(
                Common.GetWaitHandleOwner(mutex));
            mutex.Dispose();
            if (IsSecondInstanceWhenMutexHeld(peerRunning, ownerTrusted))
            {
                return true;
            }

            Logger.Log($"Single-instance mutex {mutexName} is held "
                + $"(trusted owner: {ownerTrusted}) but no peer instance is running; "
                + "treating it as squatted and continuing without the one-instance guard.");
            return false;
        }
        catch (Exception e)
        {
            // The check itself failing must not kill a legitimate instance;
            // AssertOneInstancePerDesktopSession re-checks once the form
            // exists.
            Logger.Log(e);
            return false;
        }
    }

#pragma warning disable SA1307 // Accessible fields should begin with upper-case letter
    internal static EventWaitHandle oneInstanceCheck;
#pragma warning restore SA1307

    // Release both guards before starting a replacement process (restart
    // handover), so the replacement is not mistaken for a second instance.
    // Never throws. Mutex ownership is thread-affine: when called from a
    // thread other than the one that claimed it, ReleaseMutex throws and
    // the handle close plus the replacement's wait cover the handover
    // until this process exits.
    internal static void ReleaseOneInstanceGuard()
    {
        try
        {
            oneInstanceCheck?.Close();
        }
        catch (Exception e) when (e is ObjectDisposedException or System.IO.IOException)
        {
            Logger.Log("Single-instance event close failed: " + e.Message);
        }

        oneInstanceCheck = null;

        Mutex mutex = oneInstanceMutex;
        oneInstanceMutex = null;
        bool held = oneInstanceMutexHeld;
        oneInstanceMutexHeld = false;
        if (mutex == null)
        {
            return;
        }

        try
        {
            if (held)
            {
                mutex.ReleaseMutex();
            }
        }
        catch (ApplicationException e)
        {
            Logger.Log("Single-instance mutex released by process exit instead: " + e.Message);
        }
        finally
        {
            mutex.Dispose();
        }
    }

    // True when a peer instance is still on this desktop after waiting
    // out the restart-handover window (see
    // OneInstancePeerWaitMilliseconds); false as soon as no peer is
    // present, which is the common case and costs one process scan.
    private static bool WaitForPeerInstanceToDisappear(string desktop)
    {
        long started = Environment.TickCount64;
        while (true)
        {
            bool peerRunning = HasPeerInstanceOnDesktop(desktop);
            long elapsed = Environment.TickCount64 - started;
            if (!ShouldKeepWaitingForPeerToDisappear(peerRunning, elapsed))
            {
                return peerRunning;
            }

            Thread.Sleep(OneInstancePeerPollMilliseconds);
        }
    }

    internal static void AssertOneInstancePerDesktopSession()
    {
        // Claim (or re-claim after a failed restart handover) the mutex
        // first; a genuine holder means this copy must not run.
        if (!oneInstanceMutexHeld && CheckSecondInstance(true))
        {
            Logger.TelemetryLogTrace("Second instance found (mutex).", SeverityLevel.Warning, true);
            Process.GetCurrentProcess().KillProcess(true);
            return;
        }

        string desktop = WinAPI.GetMyDesktop();
        string eventName = OneInstanceEventName(
            desktop, Process.GetCurrentProcess().SessionId);
        oneInstanceCheck = Common.CreateGlobalEvent(eventName, out bool created);

        if (created)
        {
            return;
        }

        // The name already existed. That is only a genuine second instance
        // when another copy of this executable is actually running on this
        // desktop/session; a name squatted by an unrelated process (or left
        // with a restrictive ACL, in which case CreateGlobalEvent returned
        // null) must not make this instance kill itself.
        bool ownerTrusted = oneInstanceCheck != null
            && Common.IsTrustedNamedObjectOwner(Common.GetWaitHandleOwner(oneInstanceCheck));
        if (HasPeerInstanceOnDesktop(desktop))
        {
            Logger.TelemetryLogTrace($"Second instance found: {eventName}.", SeverityLevel.Warning, true);
            Process.GetCurrentProcess().KillProcess(true);
            return;
        }

        Logger.Log($"Global event {eventName} already existed "
            + $"(trusted owner: {ownerTrusted}) but no peer instance is running; "
            + "treating it as squatted/stale and continuing without the one-instance guard.");
        oneInstanceCheck?.Close();
        oneInstanceCheck = null;
    }

    private static bool HasPeerInstanceOnDesktop(string desktop)
    {
        try
        {
            int sessionId = Process.GetCurrentProcess().SessionId;
            string executablePath = Application.ExecutablePath;
            string ownPrefsPath = PortableApplication.CurrentSettingsPath;
            string defaultPrefsPath = Path.Combine(
                Path.GetDirectoryName(executablePath) ?? AppContext.BaseDirectory,
                PortableApplication.SettingsFileName);
            string currentUserSid =
                ServiceHost.TryGetProcessUserSid(Environment.ProcessId);
            foreach (var process in Process.GetProcessesByName(Common.BinaryName))
            {
                using (process)
                {
                    try
                    {
                        if (process.Id == Environment.ProcessId
                            || process.SessionId != sessionId)
                        {
                            continue;
                        }

                        // An unreadable command line verifies nothing and
                        // is skipped (fail open): in particular an
                        // interactive copy cannot read the SYSTEM
                        // instance's command line, so it may run beside
                        // it until the single-instance guard/handover
                        // resolves the duplicate. Treating "unreadable"
                        // as a peer instead would let any same-named
                        // process suppress this instance.
                        string commandLine = ServiceHost.TryGetProcessCommandLine(process.Id);
                        if (commandLine == null
                            || !ServiceMode.TryParseCommandLineArguments(commandLine, out var arguments))
                        {
                            continue;
                        }

                        string[] argumentArray = arguments.ToArray();
                        if (IsVerifiedPeerInstance(
                                argumentArray, desktop, executablePath,
                                ownPrefsPath, defaultPrefsPath,
                                ServiceHost.TryGetProcessUserSid(process.Id),
                                currentUserSid))
                        {
                            return true;
                        }

                        string claimedDesktop = argumentArray.Length > 1
                            && !argumentArray[1].StartsWith("--", StringComparison.Ordinal)
                            ? argumentArray[1]
                            : "default";
                        if (claimedDesktop.Equals(
                                string.IsNullOrWhiteSpace(desktop) ? "default" : desktop.Trim(),
                                StringComparison.OrdinalIgnoreCase)
                            && ServiceMode.PathsEqual(argumentArray[0], executablePath)
                            && !IsAuxiliaryInvocation(argumentArray))
                        {
                            Logger.LogDebug(
                                $"Process {process.Id} claims desktop '{claimedDesktop}' "
                                + "but is not a verified peer (token or preferences "
                                + "do not match); not treating it as a second instance.");
                        }
                    }
                    catch (Exception e) when (e is InvalidOperationException
                        or System.ComponentModel.Win32Exception or NotSupportedException)
                    {
                        // Process exited while inspecting.
                    }
                }
            }
        }
        catch (Exception e)
        {
            Logger.Log(e);
        }

        return false;
    }

    internal static ID IdFromName(string name)
    {
        return MachineStuff.MachinePool.ResolveID(name);
    }

    internal static string NameFromID(ID id)
    {
        foreach (MachineInf inf in MachineStuff.MachinePool.TryFindMachineByID(id))
        {
            if (!string.IsNullOrEmpty(inf.Name))
            {
                return inf.Name;
            }
        }

        return null;
    }

    internal static bool InMachineMatrix(string name)
    {
        if (MachineMatrix == null || string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        foreach (string st in MachineMatrix)
        {
            if (!string.IsNullOrWhiteSpace(st) && st.Trim().Equals(name.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static void ClearComputerMatrix()
    {
        MachineStuff.MachineMatrix = new string[MachineStuff.MAX_MACHINE] { Common.MachineName.Trim(), string.Empty, string.Empty, string.Empty };
        MachineStuff.MachinePool.Initialize(new string[] { Common.MachineName });
        MachineStuff.UpdateMachinePoolStringSetting();
    }
}
