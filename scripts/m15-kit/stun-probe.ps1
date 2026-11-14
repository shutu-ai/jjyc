# M1.5 STUN 映射探针(B 侧免依赖版:仅需 Windows 自带 PowerShell)
# 观测口径:对公共 STUN 服务的 NAT 映射行为描述,不代表对任意 peer 的可达性。
# 用法:powershell -ExecutionPolicy Bypass -File stun-probe.ps1
param(
    [string[]]$Servers = @("stun1.l.google.com:19302", "stun.cloudflare.com:3478")
)

function Read-U16BE([byte[]]$b, [int]$o) {
    return ([uint16]$b[$o] -shl 8) -bor [uint16]$b[$o + 1]
}

function Parse-XorMapped([byte[]]$rsp) {
    if ($rsp.Length -lt 20) { return $null }
    if ((Read-U16BE $rsp 0) -ne 0x0101) { return $null }  # 非成功 Binding Response
    $magic = @(0x21, 0x12, 0xA4, 0x42)
    $i = 20
    while ($i + 4 -le $rsp.Length) {
        $attrType = Read-U16BE $rsp $i
        $attrLen = Read-U16BE $rsp ($i + 2)
        if ($attrType -eq 0x0020 -and $attrLen -ge 8) {
            $portBe = ([uint16]$rsp[$i + 4] -shl 8) -bor [uint16]$rsp[$i + 5]
            $port = $portBe -bxor 0x2112
            $ipBytes = @(
                $rsp[$i + 8] -bxor $magic[0]
                $rsp[$i + 9] -bxor $magic[1]
                $rsp[$i + 10] -bxor $magic[2]
                $rsp[$i + 11] -bxor $magic[3]
            )
            return @{ IP = ($ipBytes -join '.'); Port = $port }
        }
        $i += 4 + (($attrLen + 3) -band (-bnot 3))
    }
    return $null
}

Write-Output "=== 本机 IPv4 ==="
Get-NetIPAddress -AddressFamily IPv4 |
    Where-Object { $_.IPAddress -ne '127.0.0.1' } |
    ForEach-Object { Write-Output ("  {0}: {1}" -f $_.InterfaceAlias, $_.IPAddress) }

Write-Output "=== STUN 映射观测(同一 socket 探测两次) ==="
foreach ($server in $Servers) {
    try {
        $parts = $server.Split(':')
        $addr = [System.Net.Dns]::GetHostAddresses($parts[0]) |
            Where-Object { $_.AddressFamily -eq 'InterNetwork' } |
            Select-Object -First 1
        if ($null -eq $addr) { throw "无 IPv4 解析" }

        $udp = New-Object System.Net.Sockets.UdpClient(0)
        $localPort = ($udp.Client.LocalEndPoint -as [System.Net.IPEndPoint]).Port
        $udp.Connect($addr, [int]$parts[1])

        $req = New-Object byte[] 20
        $req[1] = 0x01                                    # Binding Request
        $req[4] = 0x21; $req[5] = 0x12; $req[6] = 0xA4; $req[7] = 0x42
        $rnd = New-Object byte[] 12
        ([System.Random]::new()).NextBytes($rnd)
        [Array]::Copy($rnd, 0, $req, 8, 12)

        $results = @()
        for ($round = 0; $round -lt 2; $round++) {
            [void]$udp.Send($req, $req.Length)
            $udp.Client.ReceiveTimeout = 4000
            $remote = New-Object System.Net.IPEndPoint([System.Net.IPAddress]::Any, 0)
            $rsp = $udp.Receive([ref]$remote)
            $m = Parse-XorMapped $rsp
            $results += if ($m) { "{0}:{1}" -f $m.IP, $m.Port } else { "解析失败" }
        }
        $udp.Close()

        $stable = ($results[0] -eq $results[1])
        Write-Output ("{0}: 本地端口 {1} -> 映射 {2} | 两次一致={3}" -f $server, $localPort, $results[0], $stable)
    }
    catch {
        Write-Output ("{0}: 探测失败 {1}" -f $server, $_.Exception.Message)
    }
}
Write-Output "=== 口径:仅为对公共 STUN 的映射观测,不代表对任意 peer 可达 ==="
