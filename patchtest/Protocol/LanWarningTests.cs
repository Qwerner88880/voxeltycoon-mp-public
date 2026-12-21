using System;
using System.IO;

namespace PatchTest;

// T-4/T-5: LAN/TCP — принятый риск только доверенной сети. UI обязан показать
// явное предупреждение и получить отдельное подтверждение перед LAN-хостом/входом.
internal static class LanWarningTests
{
    private static int _failed;

    private static void Check(string name, bool ok)
    {
        if (ok) Console.WriteLine("  PASS  " + name);
        else { _failed++; Console.WriteLine("  FAIL  " + name); }
    }

    public static int Run()
    {
        _failed = 0;
        Console.WriteLine("-- LAN trusted-network warning --");
        try
        {
            string root = FindRoot();
            string confirm = Read(root, "src", "VoxelTycoonMP.Ui", "Windows", "MpConfirmWindow.cs");
            string strings = Read(root, "src", "VoxelTycoonMP.Ui", "Common", "MpStrings.cs");
            string home = Read(root, "src", "VoxelTycoonMP.Ui", "Windows", "NetworkHomeWindow.cs");
            string guest = Read(root, "src", "VoxelTycoonMP.Ui", "Windows", "GuestConnectWindow.cs");
            string settings = Read(root, "src", "VoxelTycoonMP.Ui", "Windows", "MpSettingsTab.cs");
            string hostRoom = Read(root, "src", "VoxelTycoonMP.Ui", "Windows", "HostRoomWindow.cs");
            string flow = Read(root, "src", "VoxelTycoonMP.Ui", "Windows", "JoinFlowWindow.cs");
            string menuPatch = Read(root, "src", "VoxelTycoonMP.Patches", "Windows", "Menu", "MainMenuFrame_AddMenuItems_Patch.cs");
            string continuePatch = Read(root, "src", "VoxelTycoonMP.Patches", "Windows", "Menu", "MainMenuFrame_Continue_Patch.cs");

            Check("WARN: confirm dialog has LAN kind and both host/join helpers",
                confirm.Contains("LanWarning")
                && confirm.Contains("ShowLanJoinWarning")
                && confirm.Contains("ShowLanHostWarning")
                && confirm.Contains("mp_lan_warning_join_body")
                && confirm.Contains("mp_lan_warning_host_body"));
            Check("WARN: cancel is default and confirmation requires explicit red button",
                confirm.Contains("MpConfirmButton.Default, null")
                && confirm.Contains("MpStrings.Get(confirmKey), MpConfirmButton.Danger"));
            Check("WARN: both RU/EN localization blocks contain explicit LAN warning strings",
                Count(strings, "mp_lan_warning_title") >= 2
                && Count(strings, "mp_lan_warning_join_body") >= 2
                && Count(strings, "mp_lan_warning_host_body") >= 2
                && Count(strings, "mp_lan_warning_join_btn") >= 2
                && Count(strings, "mp_lan_warning_host_btn") >= 2
                && strings.Contains("не шифруется и не аутентифицируется")
                && strings.Contains("not encrypted or authenticated"));

            Check("WARN: create/load world require host LAN warning",
                home.Contains("ShowLanHostWarning(LoadWorldConfirmed)")
                && home.Contains("ShowLanHostWarning(HostNewWorldConfirmed)"));
            Check("WARN: home LAN sessions/recent/reconnect require join LAN warning",
                home.Contains("ShowLanJoinWarning(() => JoinByAddressConfirmed(address, hostName))")
                && home.Contains("ShowLanJoinWarning(() =>") && home.Contains("JoinByAddressConfirmed(reconnectHost, reconnectHost)"));
            Check("WARN: guest connect LAN list requires join LAN warning",
                guest.Contains("ShowLanJoinWarning(() => JoinByAddressConfirmed(address, hostName))"));
            Check("WARN: in-game host toggle requires host LAN warning",
                settings.Contains("ShowLanHostWarning(() => ModEntry.BeginHosting(\"settings toggle\"))"));
            Check("WARN: resume/resume-continue/reconnect menu require warnings",
                menuPatch.Contains("ShowLanHostWarning(ModEntry.ResumeParty)")
                && menuPatch.Contains("ShowLanJoinWarning(() =>")
                && continuePatch.Contains("ShowLanHostWarning(ModEntry.ResumeParty)"));
            Check("WARN: host room keeps persistent LAN notice",
                hostRoom.Contains("AddLanWarning()") && hostRoom.Contains("mp_room_lan_warning"));
            Check("WARN: join flow retry re-confirms LAN and shows persistent notice",
                flow.Contains("ShowLanJoinWarning(RetryConfirmed)")
                && flow.Contains("mp_flow_lan_warning")
                && Count(strings, "mp_flow_lan_warning") >= 2);
            Check("WARN: LAN entry points still reach the real join only after confirm",
                home.Contains("private void JoinByAddressConfirmed(string address, string hostName)")
                && guest.Contains("private void JoinByAddressConfirmed(string address, string hostName)")
                && flow.Contains("private void RetryConfirmed()"));
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.WriteLine("  FAIL  LAN warning suite crashed: " + ex);
            return 1;
        }
    }

    private static int Count(string text, string value)
    {
        int count = 0, at = 0;
        while ((at = text.IndexOf(value, at, StringComparison.Ordinal)) >= 0)
        {
            count++;
            at += value.Length;
        }
        return count;
    }

    private static string Read(string root, params string[] parts)
    {
        string path = root;
        foreach (string part in parts) path = Path.Combine(path, part);
        return File.ReadAllText(path);
    }

    private static string FindRoot()
    {
        string folder = AppContext.BaseDirectory;
        while (folder != null)
        {
            if (File.Exists(Path.Combine(folder, "tools", "verify_all.cmd"))) return folder;
            folder = Directory.GetParent(folder)?.FullName;
        }
        throw new InvalidOperationException("repo root not found");
    }
}
