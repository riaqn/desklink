# Run in Windows PowerShell with DeskLink running on localhost. No admin rights needed.
[CmdletBinding()]
param(
    [ValidateRange(1, 65535)][int]$Port = 47831,
    [ValidateRange(0, 2147483647)][int]$TimeoutSeconds = 0
)
$ErrorActionPreference = 'Stop'
$base = "http://127.0.0.1:$Port/v1"
$secure = Read-Host 'Paste the token from the DeskLink tray menu' -AsSecureString
$headers = @{Authorization = 'Bearer ' + [Net.NetworkCredential]::new('', $secure).Password}

function Read-DeskLink([string]$Path) {
    Invoke-RestMethod -Uri "$base/$Path" -Headers $headers -TimeoutSec $TimeoutSeconds -UseBasicParsing
}
function Send-DeskLink([string]$Path, [hashtable]$Payload = $null, [hashtable]$RequestHeaders = $headers) {
    if ($null -eq $Payload) {
        Invoke-RestMethod -Method Post -Uri "$base/$Path" -Headers $RequestHeaders -TimeoutSec $TimeoutSeconds -UseBasicParsing
    } else {
        Invoke-RestMethod -Method Post -Uri "$base/$Path" -Headers $RequestHeaders -ContentType 'application/json' -Body ($Payload | ConvertTo-Json -Compress) -TimeoutSec $TimeoutSeconds -UseBasicParsing
    }
}
function Find-DeskLinkControl($Node, [string]$Type) {
    if ($Node.type -eq $Type) { return $Node }
    foreach ($child in $Node.children) {
        $hit = Find-DeskLinkControl $child $Type
        if ($hit) { return $hit }
    }
}
function Wait-DeskLinkWindow([scriptblock]$Match) {
    # Each read requires our lease. Expiry or takeover ends the wait.
    while ($fixture.State -in 'NotStarted', 'Running') {
        $window = (Read-DeskLink 'user32/windows').windows | Where-Object -FilterScript $Match | Select-Object -First 1
        if ($window) { return $window }
        Start-Sleep -Milliseconds 200
    }
    throw "Fixture stopped before the expected window state ($($fixture.State))"
}

$fg = Read-DeskLink 'foreground'
if ([string]::IsNullOrWhiteSpace($fg.language) -or $null -eq $fg.held -or
    $fg.owned -ne $false -or $null -eq $fg.remainingSeconds -or $fg.leaseId) {
    throw 'Unexpected passive foreground response'
}
Write-Host "PASS authentication and foreground status (Windows display language $($fg.language))"

try {
    $ps = Send-DeskLink 'powershell' @{command='$PSVersionTable.PSVersion.ToString(2)'}
    if ($ps.shell -cne 'powershell' -or $ps.exitCode -ne 0 -or $ps.stdout -ne '5.1' -or $ps.truncated -ne $false) {
        throw 'Expected Windows PowerShell 5.1'
    }
    Write-Host 'PASS Windows PowerShell 5.1 execution without foreground lease'
}
catch {
    if ($_.Exception.Response.StatusCode -ne 403) { throw }
    Write-Host 'SKIP optional shell execution disabled'
}

$fixture = $null
try {
    $lease = Send-DeskLink 'foreground/try_acquire' @{name='DeskLink test'; intent='Testing desktop capture'; seconds=60}
    if (-not $lease.held) { throw "Desktop busy ($($lease.remainingSeconds) seconds remaining)" }
    if (-not $lease.leaseId) { throw 'Missing lease ID' }
    $headers['X-DeskLink-Lease'] = $lease.leaseId
    if ($lease.grantedSeconds -ne 60 -or $lease.remainingSeconds -le 0 -or $lease.remainingSeconds -gt 60) {
        throw 'Invalid lease duration'
    }
    # A second client with the same Bearer token has no right to refresh the current lease.
    $busy = Send-DeskLink 'foreground/try_acquire' @{name='Second client'; intent='Checking contention'; seconds=5} -RequestHeaders @{Authorization=$headers.Authorization}
    if ($busy.held -and $busy.leaseId) { $headers['X-DeskLink-Lease'] = $busy.leaseId }
    if ($busy.held -ne $false -or $busy.leaseId -or $busy.remainingSeconds -le 0) { throw 'Expected busy lease' }
    $extended = Send-DeskLink 'foreground/extend' @{seconds=30}
    if (-not $extended.held -or $extended.remainingSeconds -le 60 -or $extended.remainingSeconds -gt 90) {
        throw 'Lease extension failed'
    }
    Write-Host 'PASS acquisition, contention and extension'

    # Start the form only after acquiring control. UI Automation needs a separate message loop.
    $title = 'DeskLink smoke test ' + [guid]::NewGuid().ToString('N')
    $fixture = Start-Job -ArgumentList $title -ScriptBlock {
        param($title)
        Add-Type -AssemblyName System.Windows.Forms
        $form = New-Object Windows.Forms.Form
        $form.Text = $title
        $form.Width = 520
        $form.Height = 190
        $box = New-Object Windows.Forms.TextBox
        $box.Dock = 'Top'
        $box.AccessibleName = 'Test text'
        $form.Controls.Add($box)
        [Windows.Forms.Application]::Run($form)
    }
    $disp = Read-DeskLink "user32/displays"
    if (-not $disp.displays -or $disp.remainingSeconds -le 0) { throw 'Missing display or lease time' }
    $null = Send-DeskLink "user32/input/mouse" @{action='move'; x=$disp.cursor.x; y=$disp.cursor.y}
    $fgAfter = Read-DeskLink "foreground"
    if (-not $fgAfter.held -or -not $fgAfter.owned -or $fgAfter.preempted -or $fgAfter.leaseId) {
        throw 'Unexpected lease status after own mouse move'
    }
    $window = Wait-DeskLinkWindow { $_.title -eq $title }
    $id = $window.window
    Write-Host 'PASS lease ownership, display and window enumeration'
    $image = Invoke-WebRequest -Uri "$base/wgc/screenshot?window=$id&cursor=false" -Headers $headers -UseBasicParsing -TimeoutSec $TimeoutSeconds
    if ($image.Headers['Content-Type'] -ne 'image/png' -or $image.RawContentLength -lt 100) { throw 'Invalid PNG response' }
    $pngSeconds = @($image.Headers['X-DeskLink-Remaining-Seconds'])[0]
    if ([int]$pngSeconds -le 0) { throw 'Missing lease time on PNG' }
    Write-Host 'PASS Windows Graphics Capture with cursor=false and remaining time header'
    $refresh = Send-DeskLink 'foreground/acquire' @{name='DeskLink test'; intent='Testing UI Automation'; seconds=60}
    if (-not $refresh.held -or $refresh.leaseId -cne $lease.leaseId -or $refresh.grantedSeconds -ne 60 -or
        $refresh.remainingSeconds -le 0 -or $refresh.remainingSeconds -gt 60) { throw 'Lease refresh failed' }
    $root = (Read-DeskLink "uia/tree?window=$id").root
    $edit = Find-DeskLinkControl $root 'Edit'
    if (-not $edit) { throw 'No UIA Edit control' }
    $null = Send-DeskLink "uia/action" @{element=$edit.element; action='setValue'; value='DeskLink test'}
    $result = Send-DeskLink "uia/action" @{element=$edit.element; action='read'}
    if ($result.text.TrimEnd() -ne 'DeskLink test' -or $result.remainingSeconds -le 0) { throw 'Invalid UIA readback' }
    Write-Host 'PASS UI Automation tree, setValue and read'
    $null = Send-DeskLink "user32/windows/action" @{window=$id; action='minimize'}
    $null = Wait-DeskLinkWindow { $_.window -eq $id -and $_.minimized }
    Write-Host 'PASS user32 window control'
    $released = Send-DeskLink 'foreground/release'
    if ($released.held -ne $false -or $released.remainingSeconds -ne 0) { throw 'Lease release failed' }
    $headers.Remove('X-DeskLink-Lease')
    Write-Host 'PASS lease release'
}
finally {
    if ($headers['X-DeskLink-Lease']) {
        try { $null = Send-DeskLink 'foreground/release' } catch { Write-Warning 'Could not release the test lease' }
    }
    if ($fixture) {
        Stop-Job -Job $fixture
        Remove-Job -Job $fixture -Force
    }
    $headers.Clear()
    $secure.Dispose()
}
