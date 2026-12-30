#requires -Version 5.1
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'Invoke-Probe.ps1')
Add-Type -TypeDefinition @'
using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
public sealed class SyntheticProbeHandler : HttpMessageHandler {
    public static int Calls;
    public static string Body, Key, Method, Mime;
    public int Status = 200;
    public string Response = "{\"run_id\":\"1e08d234-097d-479f-a406-dcffca1277e1\"}";
    public bool Fail;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken token) {
        Calls++;
        Body = await req.Content.ReadAsStringAsync();
        Key = req.Headers.Authorization.Parameter;
        Method = req.Method.ToString();
        Mime = req.Content.Headers.ContentType.MediaType;
        if (Fail) throw new HttpRequestException("synthetic failure mock-secret");
        return new HttpResponseMessage((HttpStatusCode)Status) {
            Content = new StringContent(Response, System.Text.Encoding.UTF8, "application/json")
        };
    }
}
'@
$script:passed=0
function Assert-True([bool]$Condition,[string]$Name) {
    if (-not $Condition) { throw ('FAIL: '+$Name) }
    $script:passed++
    Write-Host ('PASS: '+$Name)
}
function Assert-Throws([scriptblock]$Action,[string]$Name) {
    $thrown=$false
    try { & $Action | Out-Null } catch { $thrown=$true }
    Assert-True $thrown $Name
}
$dir=Join-Path ([IO.Path]::GetTempPath()) ('m81-probe-test-'+[Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($dir)|Out-Null
try {
    $hostName='webhook.example.com'
    $uri=ConvertTo-VerifiedUri 'https://webhook.example.com/routine/test-path' $hostName
    Assert-True ($uri.DnsSafeHost -eq $hostName) 'verified official host'
    foreach($bad in @('http://webhook.example.com/','https://evil.example.com/','https://webhook.example.com.evil.example.com/','https://webhook.example.com:8443/','https://user@webhook.example.com/','https://webhook.example.com/#x','https://127.0.0.1/')) {
        Assert-Throws { ConvertTo-VerifiedUri $bad $hostName } ('reject '+$bad)
    }
    $p=New-ProbePayload ([Guid]'e4beb45f-0117-4813-8dc2-5ac6feb45030')
    Assert-True ($p.Count -eq 6 -and $p.request_id -eq 'e4beb45f-0117-4813-8dc2-5ac6feb45030' -and
      $p.kind -eq 'webhook_probe' -and ([DateTimeOffset]::Parse($p.expires_at)-[DateTimeOffset]::Parse($p.issued_at)).TotalMinutes -eq 30) 'exact six-field payload and expiry'
    $h=[SyntheticProbeHandler]::new()
    $receipt=Join-Path $dir 'one.jsonl'
    $o=Invoke-ProbeOnce $uri 'mock-secret' $p $receipt $h
    $lines=[IO.File]::ReadAllLines($receipt)
    $body=[SyntheticProbeHandler]::Body|ConvertFrom-Json
    Assert-True ([SyntheticProbeHandler]::Calls -eq 1 -and [SyntheticProbeHandler]::Method -eq 'POST' -and
       [SyntheticProbeHandler]::Mime -eq 'application/json' -and [SyntheticProbeHandler]::Key -eq 'mock-secret' -and
       $body.request_id -eq $p.request_id -and $body.test_token -eq $p.test_token) 'one POST; exact payload and Authorization'
    Assert-True ($o.dispatch -eq 'http_accepted' -and $o.http_status -eq 200 -and $o.run_id -eq '1e08d234-097d-479f-a406-dcffca1277e1') '200 acceptance distinct from run completion'
    Assert-True ($lines.Count -eq 2 -and $lines[0] -notmatch 'mock-secret|test-path' -and $lines[1] -notmatch 'mock-secret|test-path') 'initial/outcome receipt no credentials'
    Assert-Throws { Invoke-ProbeOnce $uri 'mock-secret' $p $receipt ([SyntheticProbeHandler]::new()) } 'duplicate receipt rejected before send'
    Assert-True ([SyntheticProbeHandler]::Calls -eq 1) 'duplicate did not invoke provider'
    $h=[SyntheticProbeHandler]::new();$h.Status=429
    $o=Invoke-ProbeOnce $uri 'mock-secret' (New-ProbePayload ([Guid]::Empty)) (Join-Path $dir '429.jsonl') $h
    Assert-True ($o.dispatch -eq 'http_non_200' -and $o.http_status -eq 429 -and [SyntheticProbeHandler]::Calls -eq 2) 'non-200 one call no retry'
    $h=[SyntheticProbeHandler]::new();$h.Fail=$true
    $o=Invoke-ProbeOnce $uri 'mock-secret' (New-ProbePayload ([Guid]::Empty)) (Join-Path $dir 'fail.jsonl') $h
    Assert-True ($o.dispatch -eq 'unknown' -and $null -eq $o.http_status -and [SyntheticProbeHandler]::Calls -eq 3) 'transport failure unknown no retry'
    $h=[SyntheticProbeHandler]::new();$h.Response='{"secret":"mock-secret","data":"'+('x'*5000)+'"}'
    $o=Invoke-ProbeOnce $uri 'mock-secret' (New-ProbePayload ([Guid]::Empty)) (Join-Path $dir 'large.jsonl') $h
    Assert-True ($o.dispatch -eq 'http_accepted' -and $null -eq $o.run_id -and [SyntheticProbeHandler]::Calls -eq 4) 'oversize JSON response not logged'
    Assert-Throws { Invoke-ProbeOnce $uri 'Bearer mock-secret' $p (Join-Path $dir 'invalid.jsonl') ([SyntheticProbeHandler]::new()) } 'bad header refused'
    Assert-True ([SyntheticProbeHandler]::Calls -eq 4 -and -not [IO.File]::Exists((Join-Path $dir 'invalid.jsonl'))) 'no bad-key dispatch'
    $scriptText=[IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Invoke-Probe.ps1'))
    Assert-True ($scriptText -match 'AllowAutoRedirect = \$false' -and $scriptText -match 'UseCookies = \$false' -and $scriptText -match 'UseDefaultCredentials = \$false') 'production handler redirect cookies credentials disabled'
    Write-Host "$script:passed tests passed; no network."
} finally { [IO.Directory]::Delete($dir,$true) }
