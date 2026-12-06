# Stand-alone ONVIF probe: prints model, stream and snapshot URLs, PTZ.  .\onvif-probe.ps1 -Ips 192.168.1.64 -Passwords 'secret1','secret2'
param([Parameter(Mandatory=$true)][string[]]$Ips, [Parameter(Mandatory=$true)][string[]]$Passwords, [string]$User = 'admin')

function New-WsseHeader($user, $pass) {
  $nonce = New-Object byte[] 16; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($nonce)
  $created = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ss.fffZ')
  $sha = [Security.Cryptography.SHA1]::Create()
  $buf = $nonce + [Text.Encoding]::UTF8.GetBytes($created + $pass)
  $digest = [Convert]::ToBase64String($sha.ComputeHash($buf))
  @"
<s:Header><Security s:mustUnderstand="1" xmlns="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd"><UsernameToken><Username>$user</Username><Password Type="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-username-token-profile-1.0#PasswordDigest">$digest</Password><Nonce EncodingType="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-soap-message-security-1.0#Base64Binary">$([Convert]::ToBase64String($nonce))</Nonce><Created xmlns="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd">$created</Created></UsernameToken></Security></s:Header>
"@
}

function Invoke-Onvif($url, $body, $header = '') {
  $env = "<?xml version=`"1.0`" encoding=`"UTF-8`"?><s:Envelope xmlns:s=`"http://www.w3.org/2003/05/soap-envelope`">$header<s:Body>$body</s:Body></s:Envelope>"
  $tmp = [IO.Path]::GetTempFileName(); [IO.File]::WriteAllText($tmp, $env)
  $out = & curl.exe -s -m 8 -H 'Content-Type: application/soap+xml; charset=utf-8' --data-binary "@$tmp" -w "`n__HTTP%{http_code}" $url
  Remove-Item $tmp
  $txt = $out -join "`n"; $code = [regex]::Match($txt, '__HTTP(\d+)').Groups[1].Value
  [pscustomobject]@{ Code = $code; Body = ($txt -replace '__HTTP\d+$','') }
}

function Get-Tag($xml, $tag) { ([regex]::Matches($xml, "<[^>]*?:?$tag[^>]*>([^<]*)</") | ForEach-Object { $_.Groups[1].Value }) }

foreach ($ip in $Ips) {
  $svc = $null
  foreach ($u in "http://${ip}:8000/onvif/device_service","http://$ip/onvif/device_service","http://${ip}:8080/onvif/device_service") {
    $r = Invoke-Onvif $u '<GetSystemDateAndTime xmlns="http://www.onvif.org/ver10/device/wsdl"/>'
    if ($r.Code -eq '200' -and $r.Body -match 'SystemDateAndTime') { $svc = $u; break }
  }
  if (-not $svc) { "$ip : no ONVIF endpoint found"; continue }
  $found = $false
  foreach ($pw in $Passwords) {
    $r = Invoke-Onvif $svc '<GetDeviceInformation xmlns="http://www.onvif.org/ver10/device/wsdl"/>' (New-WsseHeader $User $pw)
    if ($r.Code -eq '200' -and $r.Body -match 'Model') {
      $found = $true
      "$ip : ONVIF at $svc  password=$pw  maker=$(Get-Tag $r.Body 'Manufacturer') model=$(Get-Tag $r.Body 'Model') fw=$(Get-Tag $r.Body 'FirmwareVersion')"
      $caps = Invoke-Onvif $svc '<GetCapabilities xmlns="http://www.onvif.org/ver10/device/wsdl"><Category>All</Category></GetCapabilities>' (New-WsseHeader $User $pw)
      $media = [regex]::Match($caps.Body, '<[^>]*Media>\s*<[^>]*XAddr>([^<]+)').Groups[1].Value
      $ptz = [regex]::Match($caps.Body, '<[^>]*PTZ>\s*<[^>]*XAddr>([^<]+)').Groups[1].Value
      "    media=$media  ptz=$(if ($ptz) { $ptz } else { 'NONE' })"
      if ($media) {
        $p = Invoke-Onvif $media '<GetProfiles xmlns="http://www.onvif.org/ver10/media/wsdl"/>' (New-WsseHeader $User $pw)
        $tokens = [regex]::Matches($p.Body, '<[^>]*Profiles[^>]*token="([^"]+)"') | ForEach-Object { $_.Groups[1].Value }
        foreach ($t in $tokens) {
          $res = [regex]::Match(($p.Body -split "token=`"$t`"")[1], '<[^>]*Width>(\d+)<.*?<[^>]*Height>(\d+)<', 'Singleline')
          $hasPtz = ((($p.Body -split "token=`"$t`"")[1] -split 'Profiles>')[0]) -match 'PTZConfiguration'
          $su = Invoke-Onvif $media "<GetStreamUri xmlns=`"http://www.onvif.org/ver10/media/wsdl`"><StreamSetup><Stream xmlns=`"http://www.onvif.org/ver10/schema`">RTP-Unicast</Stream><Transport xmlns=`"http://www.onvif.org/ver10/schema`"><Protocol>RTSP</Protocol></Transport></StreamSetup><ProfileToken>$t</ProfileToken></GetStreamUri>" (New-WsseHeader $User $pw)
          $sn = Invoke-Onvif $media "<GetSnapshotUri xmlns=`"http://www.onvif.org/ver10/media/wsdl`"><ProfileToken>$t</ProfileToken></GetSnapshotUri>" (New-WsseHeader $User $pw)
          "    profile=$t $($res.Groups[1].Value)x$($res.Groups[2].Value) ptzcfg=$hasPtz"
          "      rtsp=$(Get-Tag $su.Body 'Uri')"
          "      snap=$(Get-Tag $sn.Body 'Uri')"
        }
      }
      break
    }
  }
  if (-not $found) { "$ip : ONVIF at $svc but neither password accepted (last HTTP $($r.Code))" }
}
