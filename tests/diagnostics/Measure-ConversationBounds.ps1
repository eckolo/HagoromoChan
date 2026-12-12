# Investigation-only: read bounds from the running SSP. No history text,
# window pixels, edits, input injection, or writes to the SSP profile.
param(
    [ValidateRange(3,60)][int]$InitialDelay = 5,
    [ValidateRange(5,120)][int]$ReproduceSeconds = 15,
    [ValidateRange(0,2147483647)][int]$DesktopProcessId = 0
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, WindowsBase
if ($DesktopProcessId -eq 0) {
    $desktop = @(Get-Process -Name 'HagoromoChan.Desktop' -ErrorAction SilentlyContinue)
    if ($desktop.Count -ne 1) { throw 'Expected one HagoromoChan.Desktop process. Specify -DesktopProcessId if needed.' }
    $DesktopProcessId = $desktop[0].Id
}
$uia = [System.Windows.Automation.AutomationElement]::RootElement
$walk = [System.Windows.Automation.TreeWalker]::RawViewWalker
$windowTitle = -join [char[]]@(0x7fbd, 0x8863, 0x3061, 0x3083, 0x3093, 0x20, 0x2d, 0x20, 0x4f1a, 0x8a71) # fixed application window title
$process = [System.Windows.Automation.PropertyCondition]::new(
    [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $DesktopProcessId)
$windowName = [System.Windows.Automation.PropertyCondition]::new(
    [System.Windows.Automation.AutomationElement]::NameProperty, $windowTitle)
$match = [System.Windows.Automation.AndCondition]::new([System.Windows.Automation.Condition[]]@($process, $windowName))

function Measure-Conversation([string]$Phase) {
    $root = $uia.FindFirst([System.Windows.Automation.TreeScope]::Children, $match)
    if ($null -eq $root) {
        return [ordered]@{ phase = $Phase; status = 'conversation-window-not-found' }
    }
    $bounds = $root.Current.BoundingRectangle
    if ($bounds.IsEmpty -or $root.Current.IsOffscreen) {
        return [ordered]@{ phase = $Phase; status = 'conversation-window-not-visible' }
    }

    $nodes = [Collections.Generic.List[object]]::new()
    $queue = [Collections.Generic.Queue[object]]::new()
    $queue.Enqueue(@{ Element = $root; Parent = -1; Depth = 0 })
    while ($queue.Count -gt 0 -and $nodes.Count -lt 180) {
        $entry = $queue.Dequeue()
        $element = $entry.Element
        $index = $nodes.Count
        try {
            $state = $element.Current
            $r = $state.BoundingRectangle
            $rect = if (-not $r.IsEmpty) {
                @([math]::Round($r.X - $bounds.X, 1), [math]::Round($r.Y - $bounds.Y, 1),
                  [math]::Round($r.Width, 1), [math]::Round($r.Height, 1))
            } else { $null }
            $readOnly = $null
            if ($state.ControlType -eq [System.Windows.Automation.ControlType]::Edit) {
                $v = $null
                if ($element.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$v)) {
                    $readOnly = ([System.Windows.Automation.ValuePattern]$v).Current.IsReadOnly
                }
            }
            $nodes.Add([ordered]@{
                node = $index; parent = $entry.Parent; type = $state.ControlType.ProgrammaticName
                box = $rect; offscreen = $state.IsOffscreen; readOnly = $readOnly
            })
            if ($entry.Depth -lt 16) {
                $child = $walk.GetFirstChild($element)
                for ($n = 0; $null -ne $child -and $n -lt 60 -and $queue.Count -lt 180; $n++) {
                    $queue.Enqueue(@{ Element = $child; Parent = $index; Depth = $entry.Depth + 1 })
                    $child = $walk.GetNextSibling($child)
                }
            }
        } catch [System.Windows.Automation.ElementNotAvailableException] {
            if ($nodes.Count -eq $index) {
                $nodes.Add([ordered]@{ node = $index; parent = $entry.Parent; unavailable = $true })
            }
        }
    }
    [ordered]@{
        phase = $Phase; status = 'ok'; boxUnits = 'screen px relative to conversation'
        window = @([math]::Round($bounds.Width, 1), [math]::Round($bounds.Height, 1))
        nodes = $nodes.ToArray()
    }
}
Write-Host "Keep the normal long history and composer open. Baseline in $InitialDelay seconds."
Start-Sleep -Seconds $InitialDelay
$before = Measure-Conversation 'before'
Write-Host "Scroll up now. Once overlap appears, stop and leave it visible. Capture in $ReproduceSeconds seconds."
try { [Console]::Beep(880, 180) } catch { }
Start-Sleep -Seconds $ReproduceSeconds
$after = Measure-Conversation 'after'
$result = Join-Path ([IO.Path]::GetTempPath()) ('HagoromoChan-window-bounds-{0}.json' -f [guid]::NewGuid().ToString('N'))
@($before, $after) | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $result -Encoding UTF8
Write-Host "LAYOUT BOUNDS: $result"
