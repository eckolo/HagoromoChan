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
$walk = [System.Windows.Automation.TreeWalker]::RawViewWalker
$windowTitle = -join [char[]]@(0x7fbd, 0x8863, 0x3061, 0x3083, 0x3093, 0x20, 0x2d, 0x20, 0x4f1a, 0x8a71)
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public static class HagoromoBoundsProbe {
    private delegate bool Callback(IntPtr handle, IntPtr arg);
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool EnumWindows(Callback cb, IntPtr arg);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint process);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr handle, out Rect rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr handle, StringBuilder text, int count);
    public sealed class Target {
        public IntPtr Handle;
        public int Width, Height;
        public bool Conversation;
    }
    public static Target[] GetTargets(uint desktopProcessId, string conversationName) {
        var targets = new List<Target>();
        EnumWindows(delegate(IntPtr handle, IntPtr arg) {
            uint owner;
            Rect rect;
            if (GetWindowThreadProcessId(handle, out owner) == 0 || owner != desktopProcessId ||
                !IsWindowVisible(handle) || !GetWindowRect(handle, out rect) ||
                rect.Right <= rect.Left || rect.Bottom <= rect.Top) return true;
            var title = new StringBuilder(256);
            GetWindowText(handle, title, title.Capacity);
            targets.Add(new Target { Handle = handle, Width = rect.Right - rect.Left,
                Height = rect.Bottom - rect.Top, Conversation = title.ToString() == conversationName });
            return true;
        }, IntPtr.Zero);
        return targets.ToArray();
    }
}
'@

function Measure-Window($Target) {
    $native = @($Target.Width, $Target.Height)
    try {
        $root = [System.Windows.Automation.AutomationElement]::FromHandle($Target.Handle)
        $bounds = $root.Current.BoundingRectangle
    } catch {
        return [ordered]@{ status = 'uia-unavailable'; conversationTitleMatched = $Target.Conversation; nativeWindow = $native }
    }
    if ($bounds.IsEmpty) {
        return [ordered]@{ status = 'uia-empty'; conversationTitleMatched = $Target.Conversation; nativeWindow = $native }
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
        status = 'ok'; boxUnits = 'screen px relative to this window'
        conversationTitleMatched = $Target.Conversation; nativeWindow = $native
        window = @([math]::Round($bounds.Width, 1), [math]::Round($bounds.Height, 1))
        nodes = $nodes.ToArray()
    }
}
function Measure-Conversation([string]$Phase) {
    $targets = @([HagoromoBoundsProbe]::GetTargets([uint32]$DesktopProcessId, $windowTitle))
    $exact = @($targets | Where-Object { $_.Conversation })
    # If the installed build uses a different caption, preserve bounded
    # geometry evidence from this SSP process rather than reporting nothing.
    $chosen = if ($exact.Count -gt 0) { $exact } else { @($targets | Select-Object -First 6) }
    $windows = @($chosen | ForEach-Object { Measure-Window $_ })
    [ordered]@{ phase = $Phase; candidateCount = $targets.Count; windows = $windows }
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
