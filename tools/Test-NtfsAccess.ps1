# Run from a 64-bit elevated Windows PowerShell after the NativeAOT release build.
# The probe uses the production broker, task registration, worker and IPC on a new VHD only.
param(
    [Parameter(Mandatory)][string]$ProbeDirectory,
    [Parameter(Mandatory)][string]$PublishedWorker,
    [Parameter(Mandatory)][string]$Report
)
$ErrorActionPreference = 'Stop'
$admin = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $admin.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Administrator required.' }
$id = [guid]::NewGuid().ToString('N').Substring(0,12)
$userName = "StQa$id"
$stage = Join-Path $env:ProgramFiles "STools-QA-$id"
$imagePath = Join-Path $stage 'fixture.vhd'
$worker = Join-Path $stage 'Workers\STools.IndexWorker.exe'
$shared = Join-Path $stage 'results'
$events = [Collections.Generic.List[string]]::new()
$success = $false
function Log([string]$value) {
    $events.Add($value)
    [IO.File]::WriteAllLines($Report, $events)
}
function Grant([string]$path, [string]$rights) {
    & icacls.exe $path /grant ("*{0}:{1}" -f $account.SID.Value,$rights) | Out-Null
    if ($LASTEXITCODE) { throw 'Fixture ACL update failed.' }
}
function DenyListing([string]$path) {
    & icacls.exe $path /deny ("*{0}:(RD)" -f $account.SID.Value) | Out-Null
    if ($LASTEXITCODE) { throw 'Fixture ACL deny failed.' }
}
try {
    if (Test-Path -LiteralPath $stage) { throw 'Fixture directory already exists.' }
    New-Item -ItemType Directory -Path $stage,$shared,(Split-Path $worker) | Out-Null
    foreach ($file in Get-ChildItem -LiteralPath $ProbeDirectory -File) {
        Copy-Item -LiteralPath $file.FullName -Destination $stage
    }
    Copy-Item -LiteralPath $PublishedWorker -Destination $worker
    $password = ConvertTo-SecureString (([guid]::NewGuid().ToString('N'))+'Aa!7') -AsPlainText -Force
    $account = New-LocalUser -Name $userName -Password $password -Description 'Temporary STools integration test'
    $users = Get-LocalGroup -SID 'S-1-5-32-545'
    if (-not (Get-LocalGroupMember -Group $users | Where-Object SID -eq $account.SID)) { Add-LocalGroupMember -Group $users -Member $account }
    Grant $shared '(OI)(CI)M'
    $diskScript = Join-Path $stage 'create.diskpart'
    [IO.File]::WriteAllLines($diskScript,@("create vdisk file=""$imagePath"" maximum=96 type=expandable","select vdisk file=""$imagePath""",'attach vdisk'))
    & diskpart.exe /s $diskScript | Out-Null
    if ($LASTEXITCODE) { throw 'Could not create disposable VHD.' }
    $image = Get-DiskImage -ImagePath $imagePath
    $disk = $image | Get-Disk
    if (!$image.Attached -or !$disk -or $disk.PartitionStyle -ne 'RAW' -or $disk.IsBoot -or $disk.IsSystem -or $disk.Size -ne 96MB) {
        throw 'Disposable disk identity check failed.'
    }
    $partition = $disk | Initialize-Disk -PartitionStyle MBR -PassThru | New-Partition -UseMaximumSize -AssignDriveLetter
    $volume = $partition | Format-Volume -FileSystem NTFS -NewFileSystemLabel "StQa$id" -Confirm:$false
    $partition = $disk | Get-Partition | Where-Object PartitionNumber -eq $partition.PartitionNumber
    if (!$partition.DriveLetter -or $partition.DriveLetter -notmatch '^[A-Z]$') { throw 'Fixture drive letter unavailable.' }
    $mount = "$($partition.DriveLetter):"
    $root = "$mount\"
    if ((Get-Volume -DriveLetter $partition.DriveLetter).FileSystemLabel -ne "StQa$id") { throw 'Fixture drive identity mismatch.' }
    $journalMessage = & fsutil.exe usn createjournal m=4194304 a=524288 $mount
    if ($LASTEXITCODE) { throw ("Fixture journal creation failed: " + ($journalMessage -join ' ')) }
    Grant $root '(OI)(CI)RX'
    foreach ($name in 'Visible','Private','Revoke') {
        $dir = Join-Path $root $name
        New-Item -ItemType Directory -Path $dir | Out-Null
        [IO.File]::WriteAllText((Join-Path $dir "Slink$name.txt"),'fixture')
    }
    for ($i=0; $i -lt 128; $i++) {
        $branch = [IO.Directory]::CreateDirectory((Join-Path $root "Visible\Branch$i"))
        for ($j=0; $j -lt 32; $j++) { [IO.File]::WriteAllText((Join-Path $branch.FullName "Sample$j.txt"),'fixture') }
    }
    DenyListing (Join-Path $root 'Private')
    Log 'Disposable standard account and NTFS fixture ready.'
    $credential = [Management.Automation.PSCredential]::new("$env:COMPUTERNAME\$userName",$password)
    $probe = Start-Process (Join-Path $stage 'STools.exe') -Credential $credential -LoadUserProfile -WorkingDirectory $stage -WindowStyle Hidden -ArgumentList @($root,('"{0}"' -f $shared)) -PassThru
    $probeHandle = $probe.Handle
    Add-Type -Name ProcessExit -Namespace SToolsQA -MemberDefinition '[DllImport("kernel32.dll", SetLastError=true)] public static extern bool GetExitCodeProcess(IntPtr process, out uint code);'
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    $ownerFile = Join-Path $shared 'owner.pid'
    while (!(Test-Path -LiteralPath $ownerFile) -and !$probe.HasExited -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 100 }
    if (!(Test-Path -LiteralPath $ownerFile)) { throw 'Original installer user probe failed.' }
    $code = (Start-Process $worker -ArgumentList @('--setup-index-access','--installer-setup','--installer-owner-process',([int]([IO.File]::ReadAllText($ownerFile)))) -WindowStyle Hidden -Wait -PassThru).ExitCode
    if ($code) { throw "Installer registration failed ($code)." }
    $principal = (Get-ScheduledTask -TaskName ('STools.Index.'+$account.SID.Value)).Principal
    if ($principal.LogonType -ne 'ServiceAccount') { throw 'Unexpected task principal.' }
    Log 'Elevated installer registration complete.'
    [IO.File]::WriteAllText((Join-Path $shared 'registered'),'ready')
    $deadline = [DateTime]::UtcNow.AddSeconds(95)
    while (!(Test-Path -LiteralPath (Join-Path $shared 'snapshot.ok')) -and !$probe.HasExited -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 200 }
    if (Test-Path -LiteralPath (Join-Path $shared 'snapshot.ok')) {
        Log 'Allowed names found and denied names absent from initial snapshot.'
        $helper = Get-Process -Name 'index-*' -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "*\Index-$($account.SID.Value)\*" } | Select-Object -First 1
        if ($helper) { Log ("SYSTEM worker after snapshot: handles={0}, privateBytes={1}" -f $helper.HandleCount,$helper.PrivateMemorySize64) }
        [IO.File]::WriteAllText((Join-Path $root 'Visible\SlinkDelta.txt'),'delta')
        [IO.File]::WriteAllText((Join-Path $root 'Private\SlinkSecretDelta.txt'),'delta')
        [IO.File]::WriteAllText((Join-Path $shared 'delta.changed'),'changed')
        while (!(Test-Path -LiteralPath (Join-Path $shared 'delta.ok')) -and !$probe.HasExited -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 100 }
        if (!(Test-Path -LiteralPath (Join-Path $shared 'delta.ok'))) { throw 'USN delta delivery failed.' }
        Log 'Allowed and denied USN file creations verified before ACL revocation.'
        DenyListing (Join-Path $root 'Revoke')
        [IO.File]::WriteAllText((Join-Path $shared 'acl.changed'),'changed')
    }
    if (!$probe.WaitForExit(30000)) { throw 'Standard-user probe timed out.' }
    if (Test-Path -LiteralPath (Join-Path $shared 'probe.log')) { Log ([IO.File]::ReadAllText((Join-Path $shared 'probe.log'))) }
    [uint32]$exitCode = 259
    if (![SToolsQA.ProcessExit]::GetExitCodeProcess($probeHandle, [ref]$exitCode) -or $exitCode -ne 0) { throw "Standard-user probe failed ($exitCode)." }
    $success = $true
} catch { Log ("FAIL " + $_.Exception.Message + " (line " + $_.InvocationInfo.ScriptLineNumber + ")") }
finally {
    $cleanup = $true
    if ($probe -and !$probe.HasExited) { $probe.Kill(); $probe.WaitForExit() }
    if ($account) {
        try {
            $taskName = 'STools.Index.' + $account.SID.Value
            if (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue) {
                $result = Start-Process $worker -ArgumentList '--setup-index-access --remove-index-access --installer-setup' -WindowStyle Hidden -Wait -PassThru
                if ($result.ExitCode -or (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue)) { throw 'Test task cleanup failed.' }
            }
            $profile = Get-CimInstance Win32_UserProfile | Where-Object SID -eq $account.SID.Value
            if ($profile -and !$profile.Special) { $profile | Remove-CimInstance }
            Remove-LocalUser -SID $account.SID
        } catch { $cleanup=$false; Log ("Cleanup: "+$_.Exception.Message) }
    }
    try {
        if ((Test-Path -LiteralPath $imagePath) -and (Get-DiskImage -ImagePath $imagePath).Attached) { Dismount-DiskImage -ImagePath $imagePath | Out-Null }
        if ((Test-Path -LiteralPath $stage) -and (Resolve-Path -LiteralPath $stage).Path -eq (Join-Path $env:ProgramFiles "STools-QA-$id")) {
            Remove-Item -LiteralPath $stage -Recurse -Force
        }
    } catch { $cleanup=$false; Log ("Cleanup: "+$_.Exception.Message) }
    if ($cleanup) { Log 'Temporary fixtures cleaned up.' }
}
if (!$success -or !$cleanup) { exit 1 }
