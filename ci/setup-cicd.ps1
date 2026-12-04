<#
  Setup AWS mot lan cho CI/CD (xem docs/CICD.md). Chay lai bao nhieu lan cung duoc.

    .\ci\setup-cicd.ps1

  Script se:
    1. Tao IAM OIDC provider cho GitHub Actions (token.actions.githubusercontent.com) neu chua co.
    2. Tao/cap nhat IAM role <RoleName>: chi repo <GitHubRepo>, nhanh <Branch> duoc assume;
       chi duoc cap nhat code + invoke 2 function shopeemini-api va shopeemini-migrator.
    3. Tao/cap nhat Lambda <MigratorFunction>: copy role, VPC, bien moi truong tu <ApiFunction>,
       nhung dat Database__MigrateOnStartup=true va timeout 300s.

  Can: AWS CLI da "aws configure" bang user co quyen admin, .NET SDK, Amazon.Lambda.Tools.
  Script chi dung ky tu ASCII de chay duoc tren Windows PowerShell 5.1.
#>
param(
    [string]$Region = "ap-southeast-1",
    [string]$GitHubRepo = "huynhtam258/ShopeeMini.Backend",
    [string]$Branch = "main",
    [string]$ApiFunction = "shopeemini-api",
    [string]$MigratorFunction = "shopeemini-migrator",
    [string]$RoleName = "shopeemini-github-deploy"
)

Set-Location (Split-Path $PSScriptRoot -Parent)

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

$account = aws sts get-caller-identity --query Account --output text
Assert-LastExit "sts get-caller-identity"
Write-Host "Account: $account | Region: $Region | Repo: $GitHubRepo@$Branch" -ForegroundColor Cyan

# ---------------------------------------------------------------------------
# 1. OIDC provider
# ---------------------------------------------------------------------------
$oidcHost = "token.actions.githubusercontent.com"
$oidcArn = "arn:aws:iam::${account}:oidc-provider/$oidcHost"

$providers = aws iam list-open-id-connect-providers --query "OpenIDConnectProviderList[].Arn" --output text
Assert-LastExit "list OIDC providers"
if (($providers -split "\s+") -contains $oidcArn) {
    Write-Host "[1/3] OIDC provider da ton tai."
}
else {
    # AWS khong con dung thumbprint de xac thuc GitHub (dung CA tin cay), nhung CLI cu van doi tham so nay.
    aws iam create-open-id-connect-provider --url "https://$oidcHost" --client-id-list sts.amazonaws.com `
        --thumbprint-list 6938fd4d98bab03faadb97b34396831e3780aea1 1c58a3a8518e8759bf075b76b750d4f2df264fcd | Out-Null
    Assert-LastExit "tao OIDC provider"
    Write-Host "[1/3] Da tao OIDC provider." -ForegroundColor Green
}

# ---------------------------------------------------------------------------
# 2. IAM role cho GitHub Actions
# ---------------------------------------------------------------------------
# Claim "sub" GitHub gui co 2 dang:
#   - mac dinh cu       : repo:owner/repo:ref:refs/heads/main
#   - immutable subject : repo:owner@<ownerId>/repo@<repoId>:ref:refs/heads/main
# Hoi GitHub (can gh CLI da dang nhap) de lay dung tien to; khong co gh thi dung dang cu.
$subPrefix = "repo:$GitHubRepo"
if (Get-Command gh -ErrorAction SilentlyContinue) {
    $fromGitHub = gh api "repos/$GitHubRepo/actions/oidc/customization/sub" --jq ".sub_claim_prefix // empty" 2>$null
    if ($LASTEXITCODE -eq 0 -and $fromGitHub) { $subPrefix = $fromGitHub.Trim() }
}
else {
    Write-Host "  (Khong co gh CLI: dung dang sub mac dinh. Neu repo bat immutable subject, xem docs/CICD.md)" -ForegroundColor Yellow
}
$subject = "${subPrefix}:ref:refs/heads/$Branch"
Write-Host "  sub = $subject"

$trustPolicy = @{
    Version   = "2012-10-17"
    Statement = @(@{
            Effect    = "Allow"
            Principal = @{ Federated = $oidcArn }
            Action    = "sts:AssumeRoleWithWebIdentity"
            Condition = @{
                StringEquals = @{
                    "${oidcHost}:aud" = "sts.amazonaws.com"
                    "${oidcHost}:sub" = $subject
                }
            }
        })
}

$fnArn = "arn:aws:lambda:${Region}:${account}:function"
$deployPolicy = @{
    Version   = "2012-10-17"
    Statement = @(@{
            Effect   = "Allow"
            Action   = @("lambda:UpdateFunctionCode", "lambda:GetFunction", "lambda:GetFunctionConfiguration", "lambda:InvokeFunction")
            Resource = @("${fnArn}:$ApiFunction", "${fnArn}:$MigratorFunction")
        })
}

$trustFile = Write-TempJson "shopeemini-trust.json" $trustPolicy
$policyFile = Write-TempJson "shopeemini-deploy-policy.json" $deployPolicy
try {
    $existingRole = aws iam list-roles --query "Roles[?RoleName=='$RoleName'].Arn" --output text
    Assert-LastExit "list roles"
    if ($existingRole) {
        aws iam update-assume-role-policy --role-name $RoleName --policy-document (To-FileUri $trustFile)
        Assert-LastExit "cap nhat trust policy"
    }
    else {
        aws iam create-role --role-name $RoleName --description "GitHub Actions deploy ShopeeMini backend" `
            --assume-role-policy-document (To-FileUri $trustFile) | Out-Null
        Assert-LastExit "tao role"
    }
    aws iam put-role-policy --role-name $RoleName --policy-name shopeemini-lambda-deploy `
        --policy-document (To-FileUri $policyFile)
    Assert-LastExit "gan policy cho role"
}
finally {
    Remove-Item $trustFile, $policyFile -ErrorAction SilentlyContinue
}
$roleArn = "arn:aws:iam::${account}:role/$RoleName"
Write-Host "[2/3] Role: $roleArn" -ForegroundColor Green

# ---------------------------------------------------------------------------
# 3. Lambda migrator
# ---------------------------------------------------------------------------
$apiCfg = aws lambda get-function-configuration --function-name $ApiFunction --region $Region --output json | ConvertFrom-Json
Assert-LastExit "doc cau hinh $ApiFunction"

# Copy bien moi truong tu API (connection string, JWT...), chi doi MigrateOnStartup.
$vars = @{}
$apiCfg.Environment.Variables.PSObject.Properties | ForEach-Object { $vars[$_.Name] = $_.Value }
$vars["Database__MigrateOnStartup"] = "true"
$envFile = Write-TempJson "shopeemini-migrator-env.json" @{ Variables = $vars }

$vpcArg = "SubnetIds=$($apiCfg.VpcConfig.SubnetIds -join ','),SecurityGroupIds=$($apiCfg.VpcConfig.SecurityGroupIds -join ',')"

try {
    $existingFn = aws lambda list-functions --region $Region --query "Functions[?FunctionName=='$MigratorFunction'].FunctionName" --output text
    Assert-LastExit "list functions"

    if ($existingFn) {
        aws lambda update-function-configuration --function-name $MigratorFunction --region $Region `
            --role $apiCfg.Role --timeout 300 --memory-size 1024 `
            --vpc-config $vpcArg --environment (To-FileUri $envFile) | Out-Null
        Assert-LastExit "cap nhat $MigratorFunction"
        aws lambda wait function-updated-v2 --function-name $MigratorFunction --region $Region
        Write-Host "[3/3] Da dong bo cau hinh $MigratorFunction tu $ApiFunction." -ForegroundColor Green
    }
    else {
        $zip = Join-Path (Get-Location) "publish/shopeemini-api.zip"
        Write-Host "Dong goi code de tao $MigratorFunction ..."
        dotnet lambda package --project-location ShopeeMiniBackEnd/ShopeeMini.API `
            --configuration Release --framework net8.0 --function-architecture arm64 --output-package $zip
        Assert-LastExit "dotnet lambda package"

        aws lambda create-function --function-name $MigratorFunction --region $Region `
            --runtime $apiCfg.Runtime --architectures arm64 --handler $apiCfg.Handler --role $apiCfg.Role `
            --zip-file "fileb://$($zip -replace '\\', '/')" --timeout 300 --memory-size 1024 `
            --description "Chay EF migration + seed cho ShopeeMini (goi boi GitHub Actions)" `
            --vpc-config $vpcArg --environment (To-FileUri $envFile) | Out-Null
        Assert-LastExit "tao $MigratorFunction"
        aws lambda wait function-active-v2 --function-name $MigratorFunction --region $Region
        Write-Host "[3/3] Da tao $MigratorFunction." -ForegroundColor Green
    }
}
finally {
    Remove-Item $envFile -ErrorAction SilentlyContinue
}

# Chi cho 1 instance migrator chay cung luc. Tai khoan moi co the bi gioi han concurrency (10) nen khong dat duoc; bo qua.
aws lambda put-function-concurrency --function-name $MigratorFunction --region $Region --reserved-concurrent-executions 1 2>$null | Out-Null
if ($LASTEXITCODE -ne 0) {
    Write-Host "  (Khong dat duoc reserved concurrency = 1, co the do gioi han concurrency cua tai khoan. Workflow da tu chan deploy chay chong nhau.)" -ForegroundColor Yellow
}

# Log group giu 14 ngay
$logGroup = "/aws/lambda/$MigratorFunction"
aws logs create-log-group --log-group-name $logGroup --region $Region 2>$null
aws logs put-retention-policy --log-group-name $logGroup --retention-in-days 14 --region $Region
Assert-LastExit "dat retention log"

Write-Host ""
Write-Host "Xong. Vao GitHub repo -> Settings -> Secrets and variables -> Actions -> tab Variables -> New repository variable:" -ForegroundColor Cyan
Write-Host "  Name : AWS_DEPLOY_ROLE_ARN"
Write-Host "  Value: $roleArn"
