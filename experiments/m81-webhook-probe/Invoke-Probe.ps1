#requires -Version 5.1
[CmdletBinding()]
param(
    [string]$ExpectedHost,
    [Guid]$RequestId = [Guid]::Empty,
    [string]$ReceiptPath = (Join-Path ([IO.Path]::GetTempPath()) 'HagoromoChan-M81-webhook-probe.jsonl')
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http

# The caller supplies only the separately verified official hostname, never
# the URL or Bearer in command arguments. No credentials in repo or receipts.
function ConvertTo-VerifiedUri([string]$Url, [string]$HostName) {
    $parsed = $null
    if ([Uri]::CheckHostName($HostName) -ne [UriHostNameType]::Dns -or
        $HostName -notmatch '^[a-zA-Z0-9.-]+$' -or $HostName -notmatch '\.') {
        throw 'ExpectedHost must be the verified official DNS hostname only.'
    }
    if (-not [Uri]::TryCreate($Url,[UriKind]::Absolute,[ref]$parsed) -or
        $parsed.Scheme -ne 'https' -or $parsed.Port -ne 443 -or
        $parsed.DnsSafeHost -ine $HostName -or $parsed.UserInfo -or $parsed.Fragment) {
        throw 'URL did not match the verified HTTPS host/port.'
    }
    return $parsed
}
function Get-SecretText([Security.SecureString]$Secret) {
    $ptr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($Secret)
    try { return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr) }
}
function New-ProbePayload([Guid]$Id) {
    if ($Id -eq [Guid]::Empty) { $Id = [Guid]::NewGuid() }
    $now = [DateTimeOffset]::UtcNow
    $token = 'M81-WEBHOOK-' + [Guid]::NewGuid().ToString('N').ToUpperInvariant()
    return [ordered]@{
        schema_version = 1
        request_id = $Id.ToString('D')
        kind = 'webhook_probe'
        test_token = $token
        issued_at = $now.ToString('o')
        expires_at = $now.AddMinutes(30).ToString('o')
    }
}
function Add-Receipt([string]$Path, [object]$Record, [bool]$Create) {
    $mode = if ($Create) { [IO.FileMode]::CreateNew } else { [IO.FileMode]::Append }
    $stream = [IO.File]::Open($Path,$mode,[IO.FileAccess]::Write,[IO.FileShare]::Read)
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes(($Record | ConvertTo-Json -Depth 4 -Compress) + "`n")
        $stream.Write($bytes,0,$bytes.Length)
        $stream.Flush($true)
    } finally { $stream.Dispose() }
}
function Get-RunIdFromResponse($Response, $CancelToken) {
    # Inspect only bounded JSON for an explicitly identified GUID, never echo body.
    $media = $Response.Content.Headers.ContentType
    if ($null -eq $media -or ($media.MediaType -ne 'application/json' -and
            $media.MediaType -notlike '*+json')) { return $null }
    $stream = $Response.Content.ReadAsStreamAsync().GetAwaiter().GetResult()
    try {
        $buf = New-Object byte[] 4097
        $total = 0
        while ($total -lt $buf.Length) {
            $n = $stream.ReadAsync($buf,$total,$buf.Length-$total,$CancelToken).GetAwaiter().GetResult()
            if ($n -eq 0) { break }
            $total += $n
        }
        if ($total -gt 4096 -or $total -eq 0) { return $null }
        $j = [Text.Encoding]::UTF8.GetString($buf,0,$total) | ConvertFrom-Json
        foreach ($name in @('run_id','runId','execution_id','executionId')) {
            $prop = $j.PSObject.Properties[$name]
            $candidate = [Guid]::Empty
            if ($null -ne $prop -and [Guid]::TryParse([string]$prop.Value,[ref]$candidate) -and
                    $candidate -ne [Guid]::Empty) { return $candidate.ToString('D') }
        }
        return $null
    } finally { $stream.Dispose() }
}
# One invocation only. Handler injection is for offline tests; the live path
# always constructs the locked-down handler below. The initial receipt uses
# atomic CreateNew, so the same trial cannot accidentally be repeated.
function Invoke-ProbeOnce($Uri, [string]$Bearer, $Payload, [string]$Path, $Handler = $null) {
    if ([string]::IsNullOrWhiteSpace($Bearer) -or $Bearer -match '\s') {
        throw 'Enter the key alone, without Bearer prefix or whitespace.'
    }
    if ($null -eq $Handler) {
        $Handler = [Net.Http.HttpClientHandler]::new()
        $Handler.AllowAutoRedirect = $false
        $Handler.UseCookies = $false
        $Handler.UseDefaultCredentials = $false
    }
    $client = [Net.Http.HttpClient]::new($Handler,$true)
    $cancel = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(20))
    $request = $null
    $response = $null
    try {
        $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Post,$Uri)
        $request.Headers.Authorization = [Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer',$Bearer)
        $request.Content = [Net.Http.StringContent]::new(
            ($Payload | ConvertTo-Json -Compress), [Text.Encoding]::UTF8, 'application/json')
        $initial = [ordered]@{ dispatch = 'dispatching'; payload = $Payload }
        # Failure to create this file aborts before any network request.
        Add-Receipt $Path $initial $true
        $outcome = [ordered]@{
            request_id = $Payload.request_id
            test_token = $Payload.test_token
            issued_at = $Payload.issued_at
            expires_at = $Payload.expires_at
            dispatch = 'unknown'
            http_status = $null
            run_id = $null
        }
        try {
            $response = $client.SendAsync($request,[Net.Http.HttpCompletionOption]::ResponseHeadersRead,$cancel.Token).GetAwaiter().GetResult()
            $outcome.http_status = [int]$response.StatusCode
            $outcome.dispatch = if ($outcome.http_status -eq 200) { 'http_accepted' } else { 'http_non_200' }
            try { $outcome.run_id = Get-RunIdFromResponse $response $cancel.Token }
            catch { $outcome.run_id = $null }
        } catch {
            # Do not print exception text: it may contain the URL or headers.
            # An unknown outcome is observe-only, never auto-retry.
            $outcome.dispatch = 'unknown'
        }
        try { Add-Receipt $Path $outcome $false }
        catch { Write-Warning 'Outcome receipt could not be appended; retain initial receipt and report output. Do not rerun.' }
        return [pscustomobject]$outcome
    } finally {
        if ($null -ne $response) { $response.Dispose() }
        if ($null -ne $request) { $request.Dispose() }
        $cancel.Dispose()
        $client.Dispose()
    }
}

if ($MyInvocation.InvocationName -ne '.') {
    try {
        if ([string]::IsNullOrWhiteSpace($ExpectedHost)) { throw 'Supply the verified official hostname with -ExpectedHost.' }
        if ([IO.File]::Exists($ReceiptPath)) { throw 'A receipt exists. Stop: inspect it instead of repeating the probe.' }
        $urlSecure = Read-Host 'Webhook URL (hidden; paste the official POST-to URL)' -AsSecureString
        $keySecure = Read-Host 'Webhook key only (hidden; no Bearer prefix)' -AsSecureString
        try {
            $uri = ConvertTo-VerifiedUri (Get-SecretText $urlSecure) $ExpectedHost
            $bearer = Get-SecretText $keySecure
            $payload = New-ProbePayload $RequestId
            Write-Host ('Destination host: ' + $ExpectedHost)
            Write-Host ($payload | ConvertTo-Json -Depth 4)
            if ((Read-Host 'One POST only; type SEND to start') -cne 'SEND') {
                Write-Host 'Cancelled; no request sent.'
                return
            }
            if ([DateTimeOffset]::UtcNow -ge [DateTimeOffset]::Parse($payload.expires_at)) { throw 'Probe expired before dispatch.' }
            $result = Invoke-ProbeOnce $uri $bearer $payload $ReceiptPath
            $result | ConvertTo-Json -Depth 4
            Write-Host 'Do not run again. Report this JSON, without the URL or key.'
        } finally {
            $bearer = $null
            $uri = $null
            $urlSecure.Dispose()
            $keySecure.Dispose()
        }
    } catch {
        # Do not reveal exception details, which can contain credentials.
        Write-Error 'Probe stopped or could not start. Check the verified hostname, receipt existence, key format, and expiry. Do not repeat a possibly dispatched probe.'
        exit 1
    }
}
