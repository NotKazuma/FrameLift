using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;

namespace FrameLift.Core;

/// <summary>
/// Starts FrameLift in the tray at sign-in. A scheduled task is the only way to do that without a permission prompt every time,
/// because FrameLift needs administrator rights. Only offered for the installed copy: a task that runs an exe as administrator
/// from a folder anyone can write to would hand those rights to whatever replaces the exe.
/// </summary>
public static class Autostart
{
    private const string TaskName = "FrameLift";

    public static bool IsOn()
    {
        try { Folder().GetTask(TaskName); return true; }
        catch (Exception e) when (e is COMException or IOException) { return false; }
    }

    public static void Set(bool on)
    {
        if (!on) { if (IsOn()) Folder().DeleteTask(TaskName, 0); return; }
        const int createOrUpdate = 6, interactiveToken = 3;
        Folder().RegisterTask(TaskName, TaskXml(Environment.ProcessPath!, WindowsIdentity.GetCurrent().User!.Value),
            createOrUpdate, null, null, interactiveToken, null);
    }

    /// <summary>The defaults would skip the task on battery and end it after three days, which is wrong for a tray app on a laptop.</summary>
    public static string TaskXml(string exe, string userSid) => $"""
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <RegistrationInfo><Description>Starts FrameLift in the tray at sign-in.</Description></RegistrationInfo>
          <Triggers><LogonTrigger><UserId>{SecurityElement.Escape(userSid)}</UserId></LogonTrigger></Triggers>
          <Principals><Principal id="Author">
            <UserId>{SecurityElement.Escape(userSid)}</UserId>
            <LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel>
          </Principal></Principals>
          <Settings>
            <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
            <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
            <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
            <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
            <Priority>5</Priority>
          </Settings>
          <Actions Context="Author"><Exec><Command>{SecurityElement.Escape(exe)}</Command><Arguments>--tray</Arguments></Exec></Actions>
        </Task>
        """;

    private static dynamic Folder()
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!)!;
        service.Connect();
        return service.GetFolder("\\");
    }
}
