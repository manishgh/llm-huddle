using System.Diagnostics;
using LlmHuddle.Infrastructure.Collaboration;

namespace LlmHuddle.Cli.Server;

internal interface ICodexDesktopLauncher
{
    bool Available {get;}
    Task<bool> OpenAsync(string workspace,CancellationToken ct);
}
internal sealed class CodexHostProjectAdapter(ICodexDesktopLauncher launcher):IHostProjectAdapter
{
    public HostProjectCapability Capability=>new("codex","Codex",launcher.Available||InstalledCliNativeAdapter.ResolveInstalled("codex") is not null,
        launcher.Available,true,"Folder-backed Codex context. When an installed desktop app is verified, explicitly open this folder using codex app PATH. No conversation or model prompt is submitted; a native project ID is not confirmed.","Open folder in Codex desktop");
    public async Task<NativeHostProjectResult> CreateNativeAsync(HostProjectBinding binding,string displayName,CancellationToken ct)=>
        await launcher.OpenAsync(binding.WorkspacePath,ct)?new("opened","Codex accepted the desktop folder-open command. The workspace opens in the installed app; no conversation or model turn was submitted, and no native project ID is claimed."):
            new("uncertain","Codex desktop folder-open did not confirm success. Inspect the app; no automatic repeat will occur.");
}
internal sealed class CodexDesktopLauncher:ICodexDesktopLauncher
{
    private string? Executable=>InstalledCliNativeAdapter.ResolveInstalled("codex");
    public bool Available=>Executable is {} executable&&DesktopInstalled(executable);
    internal static bool DesktopInstalled(string executable)
    {
        if(OperatingSystem.IsWindows())
        {
            var app=Directory.GetParent(Path.GetDirectoryName(executable)!)?.FullName;
            return app is not null&&File.Exists(Path.Combine(app,"Codex.exe"));
        }
        if(OperatingSystem.IsMacOS())return Directory.Exists("/Applications/Codex.app")||Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),"Applications","Codex.app"));
        // No verified Linux Desktop launcher contract; folder-backed CLI contexts remain available.
        return false;
    }
    public async Task<bool> OpenAsync(string workspace,CancellationToken ct)
    {
        var executable=Executable;
        if(executable is null||!DesktopInstalled(executable))throw new InvalidOperationException("An existing Codex Desktop installation is required; Huddle will not launch its installer.");
        var start=new ProcessStartInfo(executable){WorkingDirectory=workspace,UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true}.WithUtf8Streams();
        start.ArgumentList.Add("app");start.ArgumentList.Add(workspace);
        var allowed=new HashSet<string>(["PATH","SystemRoot","WINDIR","COMSPEC","PATHEXT","TEMP","TMP","TMPDIR","HOME","USERPROFILE","APPDATA","LOCALAPPDATA","XDG_CONFIG_HOME","XDG_DATA_HOME","XDG_CACHE_HOME","LANG","LC_ALL","USER","LOGNAME","CODEX_HOME"],StringComparer.OrdinalIgnoreCase);
        foreach(var key in start.Environment.Keys.Where(k=>!allowed.Contains(k)).ToArray())start.Environment.Remove(key);
        using var process=Process.Start(start)??throw new IOException("Codex Desktop launcher unavailable.");
        async Task Drain(StreamReader reader){var buffer=new char[2048];while(await reader.ReadAsync(buffer,ct)!=0){ }}
        var output=Drain(process.StandardOutput);var error=Drain(process.StandardError);
        try{await Task.WhenAll(output,error,process.WaitForExitAsync(ct));return process.ExitCode==0;}
        catch{try{if(!process.HasExited)process.Kill();}catch(InvalidOperationException){ }throw;}
    }
}
