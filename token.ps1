param([ValidateSet('User','Administrator')]$Role='User')
$ErrorActionPreference='Stop'
function ConvertTo-Base64Url([byte[]]$Bytes) {
    [Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+','-').Replace('/','_')
}
function ConvertTo-Part($Value) {
    ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes(($Value | ConvertTo-Json -Compress)))
}
$header=ConvertTo-Part @{alg='HS256';typ='JWT'}
$payload=ConvertTo-Part @{sub='dummy';role=$Role;iss='training';aud='enrolments';exp=[DateTimeOffset]::UtcNow.AddMinutes(20).ToUnixTimeSeconds()}
$data="$header.$payload"
$sig=[Security.Cryptography.HMACSHA256]::HashData([Convert]::FromBase64String($env:SigningKey),[Text.Encoding]::ASCII.GetBytes($data))
"$data.$(ConvertTo-Base64Url $sig)"
