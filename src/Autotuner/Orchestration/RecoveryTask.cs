using Microsoft.Win32.TaskScheduler;

namespace Autotuner.Orchestration
{
    // Scheduled Task de recuperación post-crash (patrón CoreCycler): se registra
    // al inicio del sweep y se elimina al terminar limpio. Si el equipo se
    // reinicia a mitad de un test, al logon corre 'autotuner resume', que marca
    // el offset en curso como fallido y concluye el sweep.
    public static class RecoveryTask
    {
        public const string TaskName = "undervolt-autotuner-recovery";

        public static void Register(string exePath, string workingDir)
        {
            using var ts = new TaskService();
            var td = ts.NewTask();
            td.RegistrationInfo.Description = "undervolt-autotuner: recuperación post-reboot de un sweep en curso";
            td.Principal.RunLevel = TaskRunLevel.Highest;
            td.Triggers.Add(new LogonTrigger
            {
                UserId = System.Security.Principal.WindowsIdentity.GetCurrent().Name,
                Delay = TimeSpan.FromSeconds(20),
            });
            td.Actions.Add(new ExecAction(exePath, "resume", workingDir));
            td.Settings.DisallowStartIfOnBatteries = false;
            td.Settings.StopIfGoingOnBatteries = false;
            td.Settings.StartWhenAvailable = true;
            ts.RootFolder.RegisterTaskDefinition(TaskName, td);
        }

        public static void Unregister()
        {
            try
            {
                using var ts = new TaskService();
                ts.RootFolder.DeleteTask(TaskName, exceptionOnNotExists: false);
            }
            catch { }
        }

        public static bool Exists()
        {
            using var ts = new TaskService();
            return ts.GetTask(TaskName) != null;
        }
    }
}
