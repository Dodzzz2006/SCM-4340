$ErrorActionPreference='Stop'
$url='http://127.0.0.1:5101/enrolments'
$user=@{Authorization="Bearer $(./token.ps1)"}
$admin=@{Authorization="Bearer $(./token.ps1 Administrator)"}
$row=Invoke-RestMethod $url -Headers $user -Method Post -ContentType application/json -Body '{"team":"Team-A","resourceId":"4340-R1","seats":3}'
$url+="/$($row.transactionId)"
Invoke-RestMethod $url -Headers $user
Invoke-RestMethod $url -Headers $admin -Method Put -ContentType application/json -Body '{"seats":5}'
Invoke-RestMethod $url -Headers $admin -Method Delete
