$ErrorActionPreference = 'Continue'
$sig = @'
[DllImport("user32.dll")] public static extern int GetGuiResources(IntPtr hProcess, int uiFlags);
[DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
[DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr l);
[DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
public delegate bool EnumProc(IntPtr h, IntPtr l);
public static System.Collections.Generic.List<IntPtr> Tops = new System.Collections.Generic.List<IntPtr>();
public static System.Collections.Generic.List<IntPtr> Kids = new System.Collections.Generic.List<IntPtr>();
static bool CbT(IntPtr h, IntPtr l){ Tops.Add(h); return true; }
static bool CbC(IntPtr h, IntPtr l){ Kids.Add(h); return true; }
public static int CountWindows(uint target){
  Tops.Clear(); Kids.Clear();
  EnumWindows(CbT, IntPtr.Zero);
  int n = 0;
  foreach(var h in Tops){ uint pid; GetWindowThreadProcessId(h, out pid); if(pid == target){ n++; EnumChildWindows(h, CbC, IntPtr.Zero); } }
  return n + Kids.Count;
}
'@
$t = @(Add-Type -MemberDefinition $sig -Name WDump -Namespace WD -PassThru)[0]

$p = Get-Process explorer | Sort-Object PagedMemorySize64 -Descending | Select-Object -First 1
if (-not $p) { 'no explorer'; exit }

'{0}  PID={1}  started={2}' -f $p.ProcessName, $p.Id, $p.StartTime
'commit     = {0:N0} MB' -f ($p.PagedMemorySize64 / 1MB)
'private    = {0:N0} MB' -f ($p.PrivateMemorySize64 / 1MB)
'working set= {0:N0} MB' -f ($p.WorkingSet64 / 1MB)
'handles    = {0}' -f $p.HandleCount
'threads    = {0}' -f $p.Threads.Count
'GDI objects= {0}' -f $t::GetGuiResources($p.Handle, 0)
'USER objs  = {0}' -f $t::GetGuiResources($p.Handle, 1)
'windows    = {0}' -f $t::CountWindows([uint32]$p.Id)
'modules    = {0}' -f @($p.Modules).Count
'our modules= {0}' -f ((@($p.Modules | Where-Object { $_.ModuleName -match 'Mhtml' }) | ForEach-Object { $_.ModuleName }) -join ',')

'--- top modules by size ---'
@($p.Modules) | Sort-Object ModuleMemorySize -Descending | Select-Object -First 8 | ForEach-Object { '{0,-32} {1,8:N1} MB  {2}' -f $_.ModuleName, ($_.ModuleMemorySize/1MB), $_.FileName }

'--- related processes ---'
foreach ($n in @('MhtmlShellHelper','msedgewebview2','prevhost','UtcDecoderHost')) {
  foreach ($x in @(Get-Process -Name $n -EA 0)) {
    '{0,-18} PID={1,-6} commit={2,6:N0} MB' -f $x.ProcessName, $x.Id, ($x.PagedMemorySize64/1MB)
  }
}
