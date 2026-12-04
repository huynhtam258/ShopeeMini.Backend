# CI/CD với GitHub Actions → AWS Lambda

Pipeline: [.github/workflows/ci-cd.yml](../.github/workflows/ci-cd.yml). Nó deploy lên **hạ tầng dựng tay** trong [AWS_DEPLOY_MANUAL.md](AWS_DEPLOY_MANUAL.md) (bản trực quan: [aws-backend-deploy.html](aws-backend-deploy.html), bước 12): Lambda `shopeemini-api`, RDS `shopeemini-db` (private) và API Gateway `shopeemini-api`, stage `dev`.

Pipeline **không tạo hay sửa hạ tầng**. Nó chỉ thay code của 2 Lambda và chạy migration. VPC, biến môi trường, API Gateway, RDS vẫn được quản lý bằng tay trên Console.

Trạng thái: đã setup xong và deploy thành công lần đầu ngày 04/12/2026 (run #2, commit `6dbe48f`).

---

## 1. Tổng quan

```
 Bạn: git push main
        │
        ▼
 ┌──────────────────────── GitHub Actions ─────────────────────────┐
 │ Job 1 "Build & kiem tra"  (chạy cả cho Pull Request)            │
 │   dotnet build -c Release                                       │
 │   dotnet ef migrations has-pending-model-changes                │
 │                                                                 │
 │ Job 2 "Deploy len AWS Lambda"  (chỉ push/Run workflow trên main)│
 │   1. dotnet lambda package (linux-arm64)                        │
 │   2. Đăng nhập AWS bằng OIDC ──────────────┐                    │
 │   3. update code + invoke migrator ──┐     │                    │
 │   4. update code API ────────────┐   │     │                    │
 │   5. smoke test ──────────┐      │   │     │                    │
 └───────────────────────────┼──────┼───┼─────┼────────────────────┘
                             │      │   │     ▼
 ┌───────────────── AWS ap-southeast-1 ─────────────────────────────┐
 │  IAM/STS: OIDC provider + role shopeemini-github-deploy          │
 │           → credential tạm 1 giờ                                 │
 │  API Gateway ◄────────────┘      │   │                           │
 │      │                           │   │                           │
 │  ┌───┼──────────── default VPC ──┼───┼─────────────────────┐     │
 │  │   ▼                           ▼   ▼                     │     │
 │  │ Lambda shopeemini-api   Lambda shopeemini-migrator      │     │
 │  │   │  MigrateOnStartup=false     │  MigrateOnStartup=true│     │
 │  │   └──────────► RDS shopeemini-db ◄──┘  (cổng 5432)      │     │
 │  └─────────────────────────────────────────────────────────┘     │
 └──────────────────────────────────────────────────────────────────┘
```

| Sự kiện | Job build | Job deploy |
|---|---|---|
| Pull request vào `main` | ✅ | — |
| Push vào `main` | ✅ | ✅ |
| Tab Actions → CI/CD → **Run workflow** (nhánh `main`) | ✅ | ✅ |
| Push chỉ sửa `docs/**`, `**/*.md`, `testing-api/**` | — | — |

### Vì sao đăng nhập AWS bằng OIDC, không dùng access key?

| Cách | Hoạt động | Rủi ro |
|---|---|---|
| Access key lưu trong GitHub Secrets | Key cố định của một IAM user | Không bao giờ hết hạn; lộ ra là người khác vào được AWS |
| **OIDC** (đang dùng) | Mỗi lần chạy, GitHub cấp cho workflow một token JWT có chữ ký, ghi "repo nào, nhánh nào". AWS STS kiểm tra token rồi cấp credential tạm **1 giờ** | Không có bí mật nào nằm trên GitHub |

Role có 2 lớp quyền:
- **Trust policy**: **ai** được mượn role. Chỉ workflow trên nhánh `main` của repo này.
- **Permission policy**: mượn rồi thì **làm được gì**. Chỉ cập nhật code và invoke 2 Lambda; không xóa được gì, không đọc được biến môi trường, không đụng tới RDS hay S3.

### Vì sao có Lambda `shopeemini-migrator`?

RDS là private, chỉ nhận cổng 5432 từ security group `shopeemini-lambda-sg`. Máy chạy của GitHub nằm ngoài internet nên **không vào được RDS** để chạy `--migrate-only` như ở máy dev. Thay vào đó pipeline nhờ một Lambda thứ hai **nằm trong VPC**:

- Cùng gói code, role, VPC, subnet, security group và biến môi trường với `shopeemini-api`. Chỉ khác `Database__MigrateOnStartup=true` và timeout 300 giây.
- Mỗi lần pipeline cập nhật code cho nó, lần invoke kế tiếp là cold start. Khi đó `Program.cs` chạy `DbSeeder.SeedAsync` (migrate + seed), rồi xử lý request giả lập `GET /api/categories` trong [ci/migrate-event.json](../ci/migrate-event.json). Trả 200 nghĩa là migrate xong và đọc DB được.
- Migration lỗi thì invoke trả `FunctionError`, pipeline **dừng trước khi thay code API**, API vẫn chạy bản cũ.
- Chỉ pipeline gọi function này; API Gateway không trỏ tới nó.

> Migrate chạy trước khi đổi code API, nên trong khoảng 10 giây code **cũ** chạy trên schema **mới**. Viết migration theo kiểu tương thích ngược: thêm cột nullable hoặc có default trước, xóa hay đổi tên cột ở một lần deploy sau.

---

## 2. Tài nguyên đã tạo

| Nơi | Tài nguyên | Tên / giá trị |
|---|---|---|
| IAM | Identity provider (OpenID Connect) | `token.actions.githubusercontent.com`, audience `sts.amazonaws.com` |
| IAM | Role cho GitHub | `shopeemini-github-deploy` |
| IAM | Inline policy của role | `shopeemini-lambda-deploy` |
| Lambda | Function chạy migration | `shopeemini-migrator` |
| CloudWatch | Log group của migrator | `/aws/lambda/shopeemini-migrator` (giữ 14 ngày) |
| GitHub | Repository variable | `AWS_DEPLOY_ROLE_ARN` = `arn:aws:iam::<ACCOUNT_ID>:role/shopeemini-github-deploy` |
| Repo | Workflow / event giả lập / script setup | `.github/workflows/ci-cd.yml`, `ci/migrate-event.json`, `ci/setup-cicd.ps1` |

Giá trị cố định trong workflow (khối `env:` đầu file): `AWS_REGION`, `API_FUNCTION`, `MIGRATOR_FUNCTION`, `API_BASE_URL`. Đổi tên function hay tạo lại API Gateway thì sửa ở đó.

---

## 3. Setup bằng tay từng bước

Đây là cách đã dùng để setup. Các bước A–C làm trên AWS Console, D trên GitHub, E là chạy thử. Muốn tự động thì xem [mục 4](#4-setup-tự-động-bằng-script).

### A. Identity provider: cho AWS tin token của GitHub

**IAM → Identity providers → Add provider**:

| Ô | Giá trị |
|---|---|
| Provider type | **OpenID Connect** |
| Provider URL | `https://token.actions.githubusercontent.com` (không có `/` ở cuối) |
| Audience | `sts.amazonaws.com` |

→ **Add provider**. IAM là dịch vụ toàn cầu, góc phải hiện "Global" là đúng. Bước này chưa cấp quyền gì; nó chỉ để AWS nhận ra token do GitHub ký.

✔ Kiểm tra: danh sách Identity providers có `token.actions.githubusercontent.com`, mục Audiences có `sts.amazonaws.com`.

### B. Role `shopeemini-github-deploy`

**B1. Tạo role**: **IAM → Roles → Create role**:
1. Trusted entity type: **Web identity**. Identity provider: `token.actions.githubusercontent.com`. Audience: `sts.amazonaws.com`. GitHub organization: `huynhtam258`. Repository: `ShopeeMini.Backend`. Branch: `main`. **Không để trống** repository và branch; để trống Console sẽ điền `*`, nghĩa là mọi repo hoặc nhánh đều mượn được role.
2. Trang Add permissions: **không tick gì** → Next.
3. Role name: `shopeemini-github-deploy` → **Create role**.

**B2. Sửa trust policy cho khớp "immutable subject"** ⚠️

Wizard của Console sinh điều kiện `sub` dạng cũ `repo:huynhtam258/ShopeeMini.Backend:ref:refs/heads/main`. Repo này bật **immutable subject**, nên token GitHub gửi `sub` kèm ID số của chủ repo và của repo. Giữ dạng cũ thì pipeline báo lỗi `Not authorized to perform sts:AssumeRoleWithWebIdentity` (lần chạy #1 đã gặp đúng lỗi này).

Mở role → tab **Trust relationships** → **Edit trust policy** → thay toàn bộ bằng (thay `<ACCOUNT_ID>`):

```json
{
    "Version": "2012-10-17",
    "Statement": [
        {
            "Effect": "Allow",
            "Action": "sts:AssumeRoleWithWebIdentity",
            "Principal": {
                "Federated": "arn:aws:iam::<ACCOUNT_ID>:oidc-provider/token.actions.githubusercontent.com"
            },
            "Condition": {
                "StringEquals": {
                    "token.actions.githubusercontent.com:aud": "sts.amazonaws.com",
                    "token.actions.githubusercontent.com:sub": "repo:huynhtam258@39258380/ShopeeMini.Backend@1408238214:ref:refs/heads/main"
                }
            }
        }
    ]
}
```

→ **Update policy**.

- `39258380` là ID của tài khoản GitHub `huynhtam258`, `1408238214` là ID của repo. Xem định dạng repo đang dùng bằng lệnh: `gh api repos/huynhtam258/ShopeeMini.Backend/actions/oidc/customization/sub` (trường `sub_claim_prefix`).
- `StringEquals`: phải khớp chính xác, không cho phép `*`.
- Dạng có ID an toàn hơn dạng cũ: dù repo bị xóa rồi người khác tạo lại repo trùng tên, repo mới có ID khác nên không mượn được role.

**B3. Gắn quyền**: role → tab Permissions → **Add permissions → Create inline policy → JSON**:

```json
{
  "Version": "2012-10-17",
  "Statement": [
    {
      "Effect": "Allow",
      "Action": [
        "lambda:UpdateFunctionCode",
        "lambda:GetFunction",
        "lambda:GetFunctionConfiguration",
        "lambda:InvokeFunction"
      ],
      "Resource": [
        "arn:aws:lambda:ap-southeast-1:<ACCOUNT_ID>:function:shopeemini-api",
        "arn:aws:lambda:ap-southeast-1:<ACCOUNT_ID>:function:shopeemini-migrator"
      ]
    }
  ]
}
```

Policy name: `shopeemini-lambda-deploy` → **Create policy**. Cảnh báo về `shopeemini-migrator` chưa tồn tại thì bỏ qua.

| Quyền | Pipeline dùng ở bước |
|---|---|
| `UpdateFunctionCode` | Upload zip lên 2 Lambda |
| `GetFunction`, `GetFunctionConfiguration` | `aws lambda wait function-updated-v2` (chờ cập nhật xong) |
| `InvokeFunction` | Gọi migrator để chạy migration |

✔ Kiểm tra bằng công cụ giả lập quyền của IAM:
```powershell
aws iam simulate-principal-policy --policy-source-arn arn:aws:iam::<ACCOUNT_ID>:role/shopeemini-github-deploy `
  --action-names lambda:UpdateFunctionCode lambda:DeleteFunction `
  --resource-arns arn:aws:lambda:ap-southeast-1:<ACCOUNT_ID>:function:shopeemini-api `
  --query "EvaluationResults[].[EvalActionName,EvalDecision]" --output text
# lambda:UpdateFunctionCode  allowed
# lambda:DeleteFunction      implicitDeny
```

### C. Lambda `shopeemini-migrator`

Làm giống hệt khi tạo `shopeemini-api` (bước 7 của tài liệu dựng tay), chỉ khác tên, timeout và một biến môi trường.

**C1. Tạo function**: **Lambda → Create function** (Console mới: *Event Functions → Create Event Function*) → **Author from scratch**:

| Ô | Giá trị |
|---|---|
| Function name | `shopeemini-migrator` |
| Runtime | **.NET 8 (C#/F#/PowerShell)** |
| Architecture | **arm64** |
| Execution role | **Use an existing role** → `shopeemini-lambda-role` (role của Lambda, **không phải** role của GitHub) |
| Additional configurations → **Enable VPC** | VPC default; tick **cả 3** subnet giống `shopeemini-api` (1a, 1b, 1c); security group **chỉ** `shopeemini-lambda-sg` |

→ **Create function** (mất khoảng 1 phút vì gắn VPC).

> Nếu Console không còn cho chọn .NET 8 (runtime đã hết hỗ trợ), tạo bằng CLI rồi cấu hình tiếp trên Console:
> ```powershell
> aws lambda create-function --function-name shopeemini-migrator --runtime dotnet8 --architectures arm64 `
>   --handler ShopeeMini.API --role arn:aws:iam::<ACCOUNT_ID>:role/shopeemini-lambda-role `
>   --zip-file fileb://publish/shopeemini-api.zip --memory-size 1024 --timeout 300 --region ap-southeast-1
> ```

**C2. Cấu hình**:

| Ở đâu | Giá trị | Lý do |
|---|---|---|
| Code → Upload from → .zip file | `publish/shopeemini-api.zip` (đóng gói như bước 7a; bản nào cũng được vì pipeline sẽ thay) | Function cần code để test |
| Code → Runtime settings → Handler | `ShopeeMini.API` | App dùng `AddAWSLambdaHosting`: handler là tên assembly |
| Configuration → General configuration | Memory **1024 MB**, Timeout **5 min** | Migration có thể lâu hơn một request |
| Configuration → Environment variables | Copy **đủ 6 biến** từ `shopeemini-api`; riêng `Database__MigrateOnStartup` = **`true`** | Điểm khác duy nhất so với API |
| Configuration → Concurrency | **Bỏ qua** | Tài khoản mới chỉ có 10 concurrency và AWS bắt giữ lại 10 cho phần chung, nên không đặt reserved được. Workflow đã có `concurrency: deploy-production` nên 2 lần deploy không chạy chồng nhau |

So sánh 2 function sau khi xong:

| | `shopeemini-api` | `shopeemini-migrator` |
|---|---|---|
| Code, runtime, architecture, handler, role | giống | giống |
| VPC, subnet, security group | giống | giống |
| 5 biến môi trường còn lại | giống | giống |
| Timeout | 30 giây | **300 giây** |
| `Database__MigrateOnStartup` | `false` | **`true`** |
| Ai gọi | API Gateway (người dùng) | Chỉ pipeline |

**C3. Test**: tab **Test** → Create new event, tên `ci-migrate`, dán nội dung [ci/migrate-event.json](../ci/migrate-event.json) → **Save** → **Test**.

✔ Kiểm tra:
- Khung xanh **Executing function: succeeded**, Response có `"statusCode": 200` và danh sách danh mục.
- CloudWatch → Log groups → `/aws/lambda/shopeemini-migrator` có `INIT_START`, `Init Duration: ~2200 ms` (gồm kết nối RDS + migrate) và `HTTP GET /api/categories responded 200`.
- Không có dòng "No migrations to apply" là bình thường: `Program.cs` chỉ ghi log EF Core từ mức Warning.
- 3 dòng cảnh báo `DataProtection ... ephemeral key` là vô hại (API dùng JWT, không dùng cookie).

**C4. Thời hạn lưu log**: CloudWatch → Log groups → tick `/aws/lambda/shopeemini-migrator` → Actions → **Edit retention setting(s)** → **2 weeks**.

### D. Biến `AWS_DEPLOY_ROLE_ARN` trên GitHub

Repo → **Settings → Secrets and variables → Actions → tab Variables** (⚠️ không phải tab Secrets) → **New repository variable**:

| Name | Value |
|---|---|
| `AWS_DEPLOY_ROLE_ARN` | `arn:aws:iam::<ACCOUNT_ID>:role/shopeemini-github-deploy` |

Workflow đọc biến này qua `${{ vars.AWS_DEPLOY_ROLE_ARN }}`. Đây là *variable* chứ không phải *secret* vì ARN không phải bí mật: biết ARN cũng không mượn được role.

✔ Kiểm tra (cần GitHub CLI: `winget install GitHub.cli`, rồi `gh auth login`):
```powershell
gh variable list --repo huynhtam258/ShopeeMini.Backend
```

### E. Chạy thử

```powershell
git push origin main
gh run watch          # hoặc tab Actions trên GitHub
```

| Job / bước | Làm gì | Thời gian (run #2) |
|---|---|---|
| **Build & kiem tra** | | 34 giây |
| Build (Release) | Biên dịch 4 project | |
| Kiem tra migration con thieu | Fail nếu sửa entity mà quên `migrations add` | |
| **Deploy len AWS Lambda** | | 1 phút 7 giây |
| Dong goi Lambda | `dotnet lambda package` cho linux-arm64 | |
| Dang nhap AWS (OIDC) | Đổi token GitHub lấy credential 1 giờ | |
| Migrate database | Update code migrator → invoke với `ci/migrate-event.json` → kiểm tra không có `FunctionError` và `statusCode` = 200 | |
| Cap nhat Lambda API | Update code `shopeemini-api`, chờ cập nhật xong | |
| Smoke test | `GET {API_BASE_URL}/api/categories` phải trả 200 (thử 5 lần, cách nhau 5 giây) | |
| Tom tat | Ghi "Deploy thanh cong" lên trang Summary | |

---

## 4. Setup tự động bằng script

[ci/setup-cicd.ps1](../ci/setup-cicd.ps1) làm A–C (trừ C3) bằng một lệnh và chạy lại nhiều lần vẫn an toàn. Cần AWS CLI đăng nhập bằng user admin và nên có `gh` đã đăng nhập: script hỏi GitHub `sub_claim_prefix` để trust policy khớp đúng dạng immutable. Không có `gh` thì script dùng dạng cũ và in cảnh báo.

```powershell
.\ci\setup-cicd.ps1
```

| Việc | Chi tiết |
|---|---|
| OIDC provider | Tạo nếu chưa có |
| Role `shopeemini-github-deploy` | Tạo hoặc cập nhật trust policy (`StringEquals` với `sub` lấy từ GitHub) và inline policy `shopeemini-lambda-deploy` |
| Lambda `shopeemini-migrator` | Chưa có thì đóng gói và tạo, copy role, VPC, biến môi trường từ `shopeemini-api`. Đã có thì đồng bộ lại cấu hình |

Cuối cùng script in ra ARN để làm bước D.

---

## 5. Kiểm tra code mới đã lên AWS chưa

### Cách 1: so mã băm (GitHub ↔ Lambda)

Lambda tự tính SHA-256 của file zip nhận được, và pipeline in mã đó ra lúc upload.

1. GitHub → tab **Actions** → lần chạy mới nhất → job **Deploy len AWS Lambda** → bước **Cap nhat Lambda API**. Dòng log dạng `pYaNMHHiu2F1…oqI=` là mã băm.
2. AWS Console → Lambda → `shopeemini-api` → tab **Code** → mục **Code properties**: xem **SHA256 hash** và **Last modified**.
3. Hai mã giống nhau nghĩa là Lambda đang chạy đúng code pipeline vừa build. `shopeemini-migrator` cũng phải có cùng mã.

> Không so với zip build ở máy: mỗi lần build .NET nhúng thời điểm build, nên cùng code vẫn ra mã băm khác.

### Cách 2: CloudTrail (ai đã thay code, lúc nào)

CloudTrail → **Event history** → Lookup attributes **Event name** = `UpdateFunctionCode20150331v2`:

| User name | Nghĩa |
|---|---|
| `GitHubActions` | Pipeline thay code |
| `root`, `tam-dev` | Người thay tay trên Console hoặc CLI |

Event name `AssumeRoleWithWebIdentity` cho thấy các lần GitHub đăng nhập AWS; cột User name là chuỗi `sub` của token. CloudTrail có thể trễ 5–15 phút.

### Cách 3: terminal

```powershell
gh run list --repo huynhtam258/ShopeeMini.Backend --limit 3
aws lambda get-function-configuration --function-name shopeemini-api --region ap-southeast-1 `
  --query "[LastModified,CodeSha256]" --output text
```

`LastModified` là giờ UTC (`+0000`), cộng 7 tiếng ra giờ Việt Nam.

---

## 6. Vận hành

| Việc | Cách làm |
|---|---|
| Deploy | Push hoặc merge vào `main` |
| Thêm migration | `dotnet ef migrations add ...` ở local, commit kèm code. Pipeline tự migrate qua migrator. **Không cần mở RDS ra public nữa** |
| Rollback code | Tab Actions → mở lần chạy xanh trước đó → **Re-run all jobs**. Hoặc `git revert` rồi push. Migration **không** tự rollback |
| Đổi biến môi trường (mật khẩu DB, JWT, CORS…) | Sửa trên `shopeemini-api` **và** `shopeemini-migrator` (hoặc chạy lại `setup-cicd.ps1` để migrator copy theo API) |
| Xem log migrate | Output bước *Migrate database*, hoặc CloudWatch `/aws/lambda/shopeemini-migrator` |
| Đổi URL API (tạo lại API Gateway) | Sửa `API_BASE_URL` trong khối `env:` của workflow |
| Nâng phiên bản action | Các action đang dùng: `actions/checkout@v7`, `actions/setup-dotnet@v6`, `actions/cache@v6`, `aws-actions/configure-aws-credentials@v6`. Cảnh báo "Node.js … is deprecated" trong Annotations nghĩa là đến lúc nâng |

## 7. Lỗi thường gặp

| Hiện tượng | Nguyên nhân / cách xử lý |
|---|---|
| `Could not assume role with OIDC: Not authorized to perform sts:AssumeRoleWithWebIdentity` | `sub` trong trust policy không khớp `sub` của token. Hay gặp nhất: repo bật immutable subject mà trust policy dùng dạng cũ (xem B2). Khác: chạy từ nhánh khác `main`, sai `AWS_DEPLOY_ROLE_ARN` |
| `Credentials could not be loaded` / role rỗng | Chưa tạo variable `AWS_DEPLOY_ROLE_ARN`, hoặc tạo nhầm bên tab Secrets |
| `AccessDeniedException ... lambda:UpdateFunctionCode` | Tên function trong workflow khác tên trong inline policy |
| `ResourceNotFoundException: shopeemini-migrator` | Chưa tạo migrator (bước C) |
| Migrate database: `FunctionError` hoặc `Task timed out` | Đọc log in ngay dưới bước đó. Timeout thường do migrator sai VPC/security group; `password authentication failed` là sai `ConnectionStrings__Default` |
| Smoke test fail nhưng migrate OK | Xem CloudWatch `/aws/lambda/shopeemini-api`; rollback bằng Re-run lần chạy cũ |
| Bước "Kiem tra migration con thieu" fail | Model đã đổi mà chưa có migration: `dotnet ef migrations add <Tên>` rồi commit |
| `update-function-code` báo runtime `dotnet8` không còn được hỗ trợ | Đã tới ngày AWS chặn cập nhật .NET 8, xem mục 8 |

## 8. Bảo mật và việc cần làm tiếp

- **Repo public**: log của Actions ai cũng đọc được. Workflow chỉ in URL API, mã commit, mã băm và log của app (app không ghi chuỗi kết nối). Tự thêm lệnh vào workflow thì **không bao giờ `echo` mật khẩu**. Pull request từ fork chỉ chạy job build; job deploy và trust policy chỉ chấp nhận nhánh `main`.
- **Không dùng tài khoản root hằng ngày**: CloudTrail cho thấy các thao tác trên Console đang làm bằng root. Bật MFA cho root và dùng IAM user (`tam-dev`) cho công việc thường ngày.
- **Runtime .NET 8**: `dotnet8` đã hết hỗ trợ từ 10/11/2026. Theo bảng runtime của AWS, từ 01/02/2027 không tạo được function mới và từ 03/03/2027 không cập nhật được code. Khi đó bước `update-function-code` sẽ fail. Trước ngày đó cần nâng project lên `net10.0` (cùng EF Core/Npgsql), đổi `--framework` trong workflow và đổi runtime của **cả 2** function sang `dotnet10`.
- **Biết commit nào đang chạy**: có thể thêm endpoint `GET /api/version` trả mã commit được gắn lúc build, để không phải so mã băm.
