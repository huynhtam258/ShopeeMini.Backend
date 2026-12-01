<#
  Deploy ShopeeMini backend len AWS bang SAM (xem docs/AWS_DEPLOY_BACKEND.md).

  Lan dau:
    .\deploy-backend.ps1 -OpenDbForMigration   # tao toan bo ha tang, mo DB cho IP may nay
    .\deploy-backend.ps1 -Migrate              # chay migration + seed tu may nay vao RDS
    .\deploy-backend.ps1                       # dong DB lai (chi Lambda ket noi duoc)

  Cac lan sau (sua code):
    .\deploy-backend.ps1

  Script chi dung ky tu ASCII de chay duoc tren Windows PowerShell 5.1.
#>
param(
    [string]$StackName = "shopeemini-be",
    [string]$Region = "ap-southeast-1",
    [string]$CorsAllowedOrigin = "http://localhost:3000",
    [switch]$OpenDbForMigration,
    [switch]$Migrate,
    [switch]$SkipBuild
)

Set-Location $PSScriptRoot

function Assert-LastExit([string]$step) {
    if ($LASTEXITCODE -ne 0) { throw "Buoc '$step' that bai (exit code $LASTEXITCODE)." }
}

function Get-StackOutput([string]$key) {
    $value = aws cloudformation describe-stacks --stack-name $StackName --region $Region `
        --query "Stacks[0].Outputs[?OutputKey=='$key'].OutputValue" --output text
    Assert-LastExit "doc output $key"
    return $value
}

# ---------------------------------------------------------------------------
# Secrets: tao 1 lan, luu vao .deploy-secrets.json (da nam trong .gitignore)
# ---------------------------------------------------------------------------
$secretsFile = Join-Path $PSScriptRoot ".deploy-secrets.json"
if (Test-Path $secretsFile) {
    $secrets = Get-Content $secretsFile -Raw | ConvertFrom-Json
}
else {
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()

    $jwtBytes = New-Object byte[] 48          # 48 byte -> 64 ky tu base64, khong co dau '='
    $rng.GetBytes($jwtBytes)

    $alphabet = [char[]]"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789"
    $pwBytes = New-Object byte[] 24
    $rng.GetBytes($pwBytes)
    $dbPassword = -join ($pwBytes | ForEach-Object { $alphabet[$_ % $alphabet.Length] })

    $secrets = [pscustomobject]@{
        DbUsername    = "shopeeadmin"
        DbPassword    = $dbPassword
        JwtSigningKey = [Convert]::ToBase64String($jwtBytes)
    }
    $secrets | ConvertTo-Json | Set-Content $secretsFile -Encoding UTF8
    Write-Host "Da tao $secretsFile (mat khau DB + JWT key). Hay sao luu file nay o noi an toan." -ForegroundColor Yellow
}

# ---------------------------------------------------------------------------
# -Migrate: chay migration + seed tu may local vao RDS (DB phai dang mo cho IP nay)
# ---------------------------------------------------------------------------
if ($Migrate) {
    $dbHost = Get-StackOutput "DbEndpoint"
    Write-Host "Migrate + seed vao $dbHost ..." -ForegroundColor Cyan

    $env:ConnectionStrings__Default = "Host=$dbHost;Port=5432;Database=shopee_mini;Username=$($secrets.DbUsername);Password=$($secrets.DbPassword);SSL Mode=Require;Timeout=30"
    $env:ASPNETCORE_ENVIRONMENT = "Production"
    try {
        dotnet run --project ShopeeMiniBackEnd/ShopeeMini.API/ShopeeMini.API.csproj --no-launch-profile -- --migrate-only
        Assert-LastExit "migrate"
    }
    finally {
        Remove-Item Env:ConnectionStrings__Default -ErrorAction SilentlyContinue
        Remove-Item Env:ASPNETCORE_ENVIRONMENT -ErrorAction SilentlyContinue
    }
    Write-Host "Xong. Nho chay lai '.\deploy-backend.ps1' (khong tham so) de dong DB." -ForegroundColor Green
    return
}

# ---------------------------------------------------------------------------
# Thong tin default VPC
# ---------------------------------------------------------------------------
$vpc = aws ec2 describe-vpcs --region $Region --filters "Name=is-default,Values=true" --query "Vpcs[0].VpcId" --output text
Assert-LastExit "tim default VPC"
if (-not $vpc -or $vpc -eq "None") {
    throw "Region $Region chua co default VPC. Chay: aws ec2 create-default-vpc --region $Region"
}

$subnets = (aws ec2 describe-subnets --region $Region --filters "Name=vpc-id,Values=$vpc" `
        --query "Subnets[].SubnetId" --output text) -split "\s+" | Where-Object { $_ }
Assert-LastExit "tim subnet"

$routeTable = aws ec2 describe-route-tables --region $Region `
    --filters "Name=vpc-id,Values=$vpc" "Name=association.main,Values=true" `
    --query "RouteTables[0].RouteTableId" --output text
Assert-LastExit "tim route table"

# Chi tao S3 Gateway Endpoint neu VPC chua co endpoint nao khac (khong tinh endpoint do chinh stack nay tao).
$ownEndpoint = aws cloudformation describe-stack-resource --stack-name $StackName --region $Region `
    --logical-resource-id S3GatewayEndpoint --query "StackResourceDetail.PhysicalResourceId" --output text 2>$null
if ($LASTEXITCODE -ne 0) { $ownEndpoint = "" }

$existingEndpoints = (aws ec2 describe-vpc-endpoints --region $Region `
        --filters "Name=vpc-id,Values=$vpc" "Name=service-name,Values=com.amazonaws.$Region.s3" "Name=vpc-endpoint-type,Values=Gateway" `
        --query "VpcEndpoints[].VpcEndpointId" --output text) -split "\s+" | Where-Object { $_ -and $_ -ne "None" -and $_ -ne $ownEndpoint }
$createS3Endpoint = if ($existingEndpoints) { "false" } else { "true" }

Write-Host "VPC: $vpc | Subnets: $($subnets -join ',') | RouteTable: $routeTable | Tao S3 endpoint: $createS3Endpoint"

# ---------------------------------------------------------------------------
# Build + deploy
# ---------------------------------------------------------------------------
$overrides = @(
    "VpcId=$vpc",
    "SubnetIds=$($subnets -join ',')",
    "RouteTableIds=$routeTable",
    "CreateS3Endpoint=$createS3Endpoint",
    "DbUsername=$($secrets.DbUsername)",
    "DbPassword=$($secrets.DbPassword)",
    "JwtSigningKey=$($secrets.JwtSigningKey)",
    "CorsAllowedOrigin=$CorsAllowedOrigin"
)

if ($OpenDbForMigration) {
    $myIp = (Invoke-RestMethod -Uri "https://checkip.amazonaws.com").Trim()
    Write-Host "Mo DB (5432) cho IP $myIp" -ForegroundColor Yellow
    $overrides += "DbPubliclyAccessible=true"
    $overrides += "AdminIpCidr=$myIp/32"
}
else {
    # Phai truyen ro AdminIpCidr=none: neu bo trong, SAM giu gia tri cu va rule mo cong van con.
    $overrides += "DbPubliclyAccessible=false"
    $overrides += "AdminIpCidr=none"
}

if (-not $SkipBuild) {
    sam build
    Assert-LastExit "sam build"
}

sam deploy --stack-name $StackName --region $Region --resolve-s3 --capabilities CAPABILITY_IAM `
    --no-fail-on-empty-changeset --parameter-overrides $overrides
Assert-LastExit "sam deploy"

$apiBase = Get-StackOutput "ApiBaseUrl"
Write-Host ""
Write-Host "API: $apiBase" -ForegroundColor Green
Write-Host "Thu: Invoke-RestMethod $apiBase/api/categories"
