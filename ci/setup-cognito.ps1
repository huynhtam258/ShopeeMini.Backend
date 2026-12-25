<#
  Tao Cognito User Pool cho ShopeeMini (xem ../../docs/PLAN_AUTH_COGNITO.md). Chay lai bao nhieu lan cung duoc:
  tai nguyen da ton tai thi giu nguyen, khong sua.

    .\ci\setup-cognito.ps1
    .\ci\setup-cognito.ps1 -AdminEmail admin@shopeemini.local -AdminPassword 'Admin@123'
    .\ci\setup-cognito.ps1 -UpdateLambda

  Script se:
    1. Tao User Pool <PoolName> (dang nhap bang email, tu xac minh email, goi Lite) neu chua co.
    2. Tao app client <ClientName>: public client KHONG co secret, SRP + refresh token,
       access token 15 phut, ID token 60 phut, refresh token 7 ngay, bat token revocation.
    3. Tao group "Admin".
    4. (Tuy chon) Tao user admin, dat mat khau co dinh va them vao group Admin.
    5. Tai JWKS cua pool va in ra cac gia tri can dien vao backend/frontend.
    6. (Tuy chon -UpdateLambda) Ghi Cognito__* vao bien moi truong cua Lambda <ApiFunction>,
       giu nguyen cac bien khac (update-function-configuration ghi de TOAN BO Environment).

  Luu y: update-user-pool-client cung ghi de toan bo cau hinh client. Script nay khong goi lenh do;
  muon sua client thi describe-user-pool-client truoc roi gui lai du moi truong.

  Can: AWS CLI da "aws configure". Script chi dung ky tu ASCII de chay duoc tren Windows PowerShell 5.1.
#>
param(
    [string]$Region = "ap-southeast-1",
    [string]$PoolName = "shopeemini-users",
    [string]$ClientName = "shopeemini-web",
    [string]$AdminGroup = "Admin",
    [string]$AdminEmail = "",
    [string]$AdminPassword = "",
    [string]$AdminFullName = "Shop Administrator",
    [switch]$UpdateLambda,
    [string]$ApiFunction = "shopeemini-api"
)

$ErrorActionPreference = "Stop"

function Assert-LastExit([string]$step) {
    if ($LASTEXITCODE -ne 0) { throw "Buoc '$step' that bai (exit code $LASTEXITCODE)." }
}

# AWS CLI doc file://; ghi UTF-8 KHONG BOM (Set-Content -Encoding UTF8 cua PS 5.1 co BOM, CLI se bao loi JSON).
function Write-TempJson([string]$name, $object) {
    $path = Join-Path ([IO.Path]::GetTempPath()) $name
    [IO.File]::WriteAllText($path, ($object | ConvertTo-Json -Depth 10 -Compress))
    return $path
}

function To-FileUri([string]$path) { return "file://" + ($path -replace '\\', '/') }

# ---------------------------------------------------------------------------
# 1. User Pool
# ---------------------------------------------------------------------------
$poolId = aws cognito-idp list-user-pools --max-results 60 --region $Region `
    --query "UserPools[?Name=='$PoolName'].Id | [0]" --output text
Assert-LastExit "list-user-pools"

if ($poolId -and $poolId -ne "None") {
    Write-Host "[1/6] User pool da ton tai: $poolId"
}
else {
    $poolInput = @{
        PoolName                = $PoolName
        UserPoolTier            = "LITE"
        UsernameAttributes      = @("email")
        UsernameConfiguration   = @{ CaseSensitive = $false }
        AutoVerifiedAttributes  = @("email")
        DeletionProtection      = "ACTIVE"
        MfaConfiguration        = "OFF"
        Policies                = @{
            PasswordPolicy = @{
                MinimumLength                 = 8
                RequireUppercase              = $false
                RequireLowercase              = $false
                RequireNumbers                = $false
                RequireSymbols                = $false
                TemporaryPasswordValidityDays = 7
            }
        }
        Schema                  = @(
            @{ Name = "name"; AttributeDataType = "String"; Required = $true; Mutable = $true }
        )
        AccountRecoverySetting  = @{ RecoveryMechanisms = @(@{ Priority = 1; Name = "verified_email" }) }
        AdminCreateUserConfig   = @{ AllowAdminCreateUserOnly = $false }
        EmailConfiguration      = @{ EmailSendingAccount = "COGNITO_DEFAULT" }
        VerificationMessageTemplate = @{
            DefaultEmailOption = "CONFIRM_WITH_CODE"
            EmailSubject       = "ShopeeMini - Ma xac minh"
            EmailMessage       = "Ma xac minh ShopeeMini cua ban la {####}"
        }
    }
    $file = Write-TempJson "shopeemini-pool.json" $poolInput
    $poolId = aws cognito-idp create-user-pool --region $Region --cli-input-json (To-FileUri $file) `
        --query "UserPool.Id" --output text
    Assert-LastExit "create-user-pool"
    Write-Host "[1/6] Da tao user pool: $poolId" -ForegroundColor Green
}

# ---------------------------------------------------------------------------
# 2. App client (public, khong secret)
# ---------------------------------------------------------------------------
$clientId = aws cognito-idp list-user-pool-clients --user-pool-id $poolId --max-results 60 --region $Region `
    --query "UserPoolClients[?ClientName=='$ClientName'].ClientId | [0]" --output text
Assert-LastExit "list-user-pool-clients"

if ($clientId -and $clientId -ne "None") {
    Write-Host "[2/6] App client da ton tai: $clientId"
}
else {
    $clientInput = @{
        UserPoolId                 = $poolId
        ClientName                 = $ClientName
        GenerateSecret             = $false
        ExplicitAuthFlows          = @("ALLOW_USER_SRP_AUTH", "ALLOW_REFRESH_TOKEN_AUTH")
        AccessTokenValidity        = 15
        IdTokenValidity            = 60
        RefreshTokenValidity       = 7
        TokenValidityUnits         = @{ AccessToken = "minutes"; IdToken = "minutes"; RefreshToken = "days" }
        EnableTokenRevocation      = $true
        PreventUserExistenceErrors = "ENABLED"
        ReadAttributes             = @("email", "email_verified", "name", "phone_number", "phone_number_verified")
        WriteAttributes            = @("email", "name", "phone_number")
    }
    $file = Write-TempJson "shopeemini-client.json" $clientInput
    $clientId = aws cognito-idp create-user-pool-client --region $Region --cli-input-json (To-FileUri $file) `
        --query "UserPoolClient.ClientId" --output text
    Assert-LastExit "create-user-pool-client"
    Write-Host "[2/6] Da tao app client: $clientId" -ForegroundColor Green
}

# ---------------------------------------------------------------------------
# 3. Group Admin
# ---------------------------------------------------------------------------
$groups = aws cognito-idp list-groups --user-pool-id $poolId --region $Region --query "Groups[].GroupName" --output text
Assert-LastExit "list-groups"
if (($groups -split "\s+") -contains $AdminGroup) {
    Write-Host "[3/6] Group '$AdminGroup' da ton tai."
}
else {
    aws cognito-idp create-group --user-pool-id $poolId --group-name $AdminGroup --precedence 0 `
        --description "Chu shop ShopeeMini" --region $Region | Out-Null
    Assert-LastExit "create-group"
    Write-Host "[3/6] Da tao group '$AdminGroup'." -ForegroundColor Green
}

# ---------------------------------------------------------------------------
# 4. User admin (tuy chon)
# ---------------------------------------------------------------------------
if ($AdminEmail) {
    if (-not $AdminPassword) { throw "Can -AdminPassword khi dung -AdminEmail." }

    $existing = aws cognito-idp list-users --user-pool-id $poolId --region $Region `
        --filter "email = `"$AdminEmail`"" --query "Users[0].Username" --output text
    Assert-LastExit "list-users"

    if ($existing -and $existing -ne "None") {
        $adminUsername = $existing
        Write-Host "[4/6] User $AdminEmail da ton tai."
    }
    else {
        # email_verified=true: admin khong can nhan email; MessageAction SUPPRESS: khong gui email moi.
        $adminUsername = aws cognito-idp admin-create-user --user-pool-id $poolId --region $Region `
            --username $AdminEmail --message-action SUPPRESS `
            --user-attributes Name=email,Value=$AdminEmail Name=email_verified,Value=true "Name=name,Value=$AdminFullName" `
            --query "User.Username" --output text
        Assert-LastExit "admin-create-user"
        Write-Host "[4/6] Da tao user $AdminEmail." -ForegroundColor Green
    }

    aws cognito-idp admin-set-user-password --user-pool-id $poolId --region $Region `
        --username $adminUsername --password $AdminPassword --permanent
    Assert-LastExit "admin-set-user-password"

    aws cognito-idp admin-add-user-to-group --user-pool-id $poolId --region $Region `
        --username $adminUsername --group-name $AdminGroup
    Assert-LastExit "admin-add-user-to-group"
    Write-Host "      Da dat mat khau va them vao group '$AdminGroup'."
}
else {
    Write-Host "[4/6] Bo qua tao admin (khong co -AdminEmail)."
}

# ---------------------------------------------------------------------------
# 5. JWKS
# ---------------------------------------------------------------------------
$issuer = "https://cognito-idp.$Region.amazonaws.com/$poolId"
$jwks = (Invoke-RestMethod -Uri "$issuer/.well-known/jwks.json") | ConvertTo-Json -Depth 5 -Compress
Write-Host "[5/6] Da tai JWKS ($($jwks.Length) ky tu)."

# ---------------------------------------------------------------------------
# 6. Bien moi truong Lambda (tuy chon)
# ---------------------------------------------------------------------------
if ($UpdateLambda) {
    $current = aws lambda get-function-configuration --function-name $ApiFunction --region $Region `
        --query "Environment.Variables" --output json | ConvertFrom-Json
    Assert-LastExit "get-function-configuration"

    $variables = @{}
    if ($current) { $current.PSObject.Properties | ForEach-Object { $variables[$_.Name] = $_.Value } }
    $variables["Cognito__Region"] = $Region
    $variables["Cognito__UserPoolId"] = $poolId
    $variables["Cognito__AppClientId"] = $clientId
    $variables["Cognito__Jwks"] = $jwks

    $file = Write-TempJson "shopeemini-lambda-env.json" @{ Variables = $variables }
    aws lambda update-function-configuration --function-name $ApiFunction --region $Region `
        --environment (To-FileUri $file) | Out-Null
    Assert-LastExit "update-function-configuration"
    aws lambda wait function-updated-v2 --function-name $ApiFunction --region $Region
    Write-Host "[6/6] Da cap nhat bien moi truong Cognito__* cho $ApiFunction ($($variables.Count) bien)." -ForegroundColor Green
}
else {
    Write-Host "[6/6] Bo qua cap nhat Lambda (them -UpdateLambda de ghi Cognito__* vao $ApiFunction)."
}

Write-Host ""
Write-Host "=== Backend (appsettings.Development.json hoac bien moi truong) ===" -ForegroundColor Cyan
Write-Host "Cognito__Region=$Region"
Write-Host "Cognito__UserPoolId=$poolId"
Write-Host "Cognito__AppClientId=$clientId"
Write-Host "Cognito__Jwks=<chi can tren Lambda; local de trong de backend tu tai>"
Write-Host ""
Write-Host "=== Frontend (front-end/.env.local) ===" -ForegroundColor Cyan
Write-Host "NEXT_PUBLIC_COGNITO_USER_POOL_ID=$poolId"
Write-Host "NEXT_PUBLIC_COGNITO_CLIENT_ID=$clientId"
