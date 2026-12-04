# CI/CD với GitHub Actions

Pipeline: [.github/workflows/ci-cd.yml](../.github/workflows/ci-cd.yml). Nó deploy lên **hạ tầng dựng tay** trong [AWS_DEPLOY_MANUAL.md](AWS_DEPLOY_MANUAL.md): Lambda `shopeemini-api`, RDS `shopeemini-db` (private) và API Gateway `shopeemini-api` stage `dev`. Pipeline không tạo hay sửa hạ tầng, chỉ thay code Lambda và chạy migration.

```
Pull request → main          Push → main (hoặc Run workflow bằng tay)
┌───────────────────┐        ┌───────────────────┐
│ build             │        │ build             │
│  dotnet build     │        │  (như bên trái)   │
│  ef has-pending-  │        └─────────┬─────────┘
│  model-changes    │                  ▼
└───────────────────┘        ┌──────────────────────────────────────────┐
                             │ deploy (OIDC → role shopeemini-github-deploy)│
                             │ 1. dotnet lambda package (linux-arm64)     │
                             │ 2. update code shopeemini-migrator          │
                             │    → invoke → cold start chạy migrate+seed  │
                             │ 3. update code shopeemini-api               │
                             │ 4. smoke test GET /api/categories = 200     │
                             └──────────────────────────────────────────┘
```

## Vì sao có Lambda `shopeemini-migrator`

RDS không public, nên runner GitHub không kết nối được để chạy `--migrate-only` như ở máy local. Thay vào đó dùng một Lambda thứ hai **nằm trong VPC**:

- Cùng gói code, cùng role, VPC, security group và biến môi trường với `shopeemini-api`, chỉ khác `Database__MigrateOnStartup=true` và timeout 300s.
- Mỗi lần CI cập nhật code cho nó, lần invoke kế tiếp là cold start, và `Program.cs` chạy `DbSeeder.SeedAsync` (migrate + seed) trước khi xử lý request. Request giả lập trong [ci/migrate-event.json](../ci/migrate-event.json) là `GET /api/categories`, nên trả 200 cũng có nghĩa là truy vấn DB chạy được.
- Migration lỗi thì invoke trả `FunctionError`, job dừng **trước** khi thay code API, và API vẫn chạy bản cũ.
- Chỉ CI gọi function này; API Gateway không trỏ tới nó.

> Migrate chạy trước khi đổi code API, nên trong vài giây đó code **cũ** chạy trên schema **mới**. Viết migration theo kiểu tương thích ngược: thêm cột nullable hoặc có default trước, xóa hay đổi tên cột ở một lần deploy sau.

## Setup bằng tay từng bước (để hiểu)

Có 5 bước. Bước A–C làm trên AWS, D trên GitHub, E là chạy thử. Script ở phần sau làm đúng A–C một cách tự động.

```
GitHub Actions ──(1) xin OIDC token──► GitHub (token ký: "repo X, nhánh main")
      │
      └─(2) đưa token cho AWS STS ──► IAM kiểm tra: provider đáng tin? (A)
                                       trust policy của role khớp repo/nhánh? (B)
      ◄─(3) credential tạm 1 giờ ────┘
      │
      └─(4) gọi Lambda API: update code / invoke  (chỉ những quyền role cho phép)
```

### A. Tạo Identity provider (cho AWS tin GitHub)
Console → **IAM → Identity providers → Add provider**:
- Provider type: **OpenID Connect**
- Provider URL: `https://token.actions.githubusercontent.com`
- Audience: `sts.amazonaws.com`
- **Add provider**

> Đây là cách đăng nhập "không mật khẩu": mỗi lần chạy, GitHub phát cho workflow một token JWT có chữ ký, trong đó ghi repo, nhánh và người kích hoạt. AWS kiểm tra chữ ký bằng khóa công khai của GitHub. Vì vậy **không cần** lưu access key lên GitHub; key lưu ở đó có thể bị lộ và không bao giờ hết hạn.

### B. Tạo IAM role cho GitHub Actions
Console → **IAM → Roles → Create role**:
1. Trusted entity type: **Web identity**
   - Identity provider: `token.actions.githubusercontent.com`
   - Audience: `sts.amazonaws.com`
   - GitHub organization: `huynhtam258`
   - GitHub repository: `ShopeeMini.Backend`
   - GitHub branch: `main`
   → Next
2. Permissions: **không tick gì** → Next (gắn inline policy ở bước 4).
3. Role name: `shopeemini-github-deploy` → **Create role**.
4. Mở role → **Add permissions → Create inline policy → JSON** (thay `<ACCOUNT_ID>`):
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
   Policy name: `shopeemini-lambda-deploy` → **Create policy**.
5. Tab **Trust relationships** → **Edit trust policy**, sửa `Condition` thành:
   ```json
   "StringEquals": {
     "token.actions.githubusercontent.com:aud": "sts.amazonaws.com",
     "token.actions.githubusercontent.com:sub": "repo:huynhtam258@39258380/ShopeeMini.Backend@1408238214:ref:refs/heads/main"
   }
   ```
   Điều kiện `sub` quan trọng nhất: thiếu nó thì **bất kỳ repo nào trên GitHub** cũng assume được role của bạn.

   > ⚠️ Wizard của Console sinh `sub` dạng cũ `repo:huynhtam258/ShopeeMini.Backend:...`. Repo này lại bật **immutable subject**, nên GitHub gửi `sub` kèm ID số của chủ repo và của repo (`owner@<id>/repo@<id>`). Nếu giữ dạng cũ, bước đăng nhập AWS sẽ báo `Not authorized to perform sts:AssumeRoleWithWebIdentity`. Muốn xem repo đang dùng dạng nào: `gh api repos/huynhtam258/ShopeeMini.Backend/actions/oidc/customization/sub` (đọc trường `sub_claim_prefix`). Dạng có ID an toàn hơn: dù repo bị xóa rồi người khác tạo lại repo trùng tên, repo mới cũng không mượn được role.
6. Copy **ARN** của role (dạng `arn:aws:iam::<ACCOUNT_ID>:role/shopeemini-github-deploy`) để dùng ở bước D.

> Hai lớp quyền: *trust policy* trả lời câu hỏi "**ai** được đeo role này" (chỉ workflow trên nhánh main của repo bạn), còn *permission policy* trả lời "đeo vào rồi **làm được gì**" (chỉ thay code và gọi 2 function, không xóa được gì, không đụng tới RDS hay S3).

### C. Tạo Lambda `shopeemini-migrator`
Console không còn cho chọn runtime .NET 8 khi tạo function mới, nên bước tạo dùng CLI. Cần file zip (Bước 7a trong [AWS_DEPLOY_MANUAL.md](AWS_DEPLOY_MANUAL.md)):
```powershell
dotnet lambda package --project-location ShopeeMiniBackEnd/ShopeeMini.API `
  --configuration Release --framework net8.0 --function-architecture arm64 `
  --output-package "$PWD\publish\shopeemini-api.zip"

$acct = aws sts get-caller-identity --query Account --output text
aws lambda create-function --function-name shopeemini-migrator --runtime dotnet8 --architectures arm64 `
  --handler ShopeeMini.API --role "arn:aws:iam::${acct}:role/shopeemini-lambda-role" `
  --zip-file fileb://publish/shopeemini-api.zip --memory-size 1024 --timeout 300
```
Phần còn lại làm trên Console → **Lambda → `shopeemini-migrator` → Configuration**:

| Mục | Giá trị | Lý do |
|---|---|---|
| **VPC** → Edit | Default VPC, **cùng các subnet** và **cùng security group `shopeemini-lambda-sg`** như `shopeemini-api` | RDS chỉ nhận kết nối từ `shopeemini-lambda-sg` |
| **Environment variables** | Copy **đủ 6 biến** từ `shopeemini-api`, riêng `Database__MigrateOnStartup` = **`true`** | Đây là điểm khác duy nhất: function này migrate khi khởi động |
| **Concurrency** → Reserved concurrency | `1` (nếu tài khoản báo không đủ concurrency thì bỏ qua) | Không để 2 lần migrate chạy cùng lúc |
| CloudWatch → log group `/aws/lambda/shopeemini-migrator` | Retention 2 weeks | Không lưu log mãi |

Thử ngay (giống hệt bước *Migrate database* của pipeline):
```powershell
aws lambda invoke --function-name shopeemini-migrator --cli-binary-format raw-in-base64-out `
  --payload file://ci/migrate-event.json --log-type Tail out.json --query LogResult --output text |
  ForEach-Object { [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($_)) }
Get-Content out.json   # phải thấy "statusCode":200
Remove-Item out.json
```

### D. Khai báo role trên GitHub
GitHub repo → **Settings → Secrets and variables → Actions → tab Variables → New repository variable**:

| Name | Value |
|---|---|
| `AWS_DEPLOY_ROLE_ARN` | ARN copy ở bước B.6 |

Đây là *variable*, không phải *secret*: ARN không phải bí mật, và chỉ đúng repo + nhánh mới assume được role.

### E. Chạy thử
`git push` lên `main` (hoặc tab **Actions → CI/CD → Run workflow**). Mở lần chạy trong tab Actions và theo dõi từng bước. Đọc phần *Lỗi thường gặp* nếu có bước đỏ.

---

## Setup tự động bằng script

### 1. Tạo quyền trên AWS
Trong `back-end/`, với AWS CLI đang đăng nhập bằng user admin (như lúc dựng tay):
```powershell
.\ci\setup-cicd.ps1
```
Script chạy lại nhiều lần cũng được. Nó làm 3 việc:

| Việc | Chi tiết |
|---|---|
| OIDC provider `token.actions.githubusercontent.com` | Cho phép AWS tin token do GitHub Actions phát. **Không lưu access key nào trên GitHub** |
| Role `shopeemini-github-deploy` | Chỉ repo `huynhtam258/ShopeeMini.Backend`, nhánh `main` được assume. Quyền: `UpdateFunctionCode`, `GetFunction`, `GetFunctionConfiguration` và `InvokeFunction` trên đúng 2 function |
| Lambda `shopeemini-migrator` | Copy cấu hình từ `shopeemini-api`. Nếu đã có thì đồng bộ lại biến môi trường |

Cuối cùng script in ra ARN của role.

### 2. Khai báo role trên GitHub
GitHub repo → **Settings → Secrets and variables → Actions → tab Variables → New repository variable**:

| Name | Value |
|---|---|
| `AWS_DEPLOY_ROLE_ARN` | `arn:aws:iam::<account>:role/shopeemini-github-deploy` (in ra ở bước 1) |

Đây là *variable*, không phải *secret*: ARN không phải bí mật, và chỉ đúng repo + nhánh mới assume được.

### 3. Chạy thử
Push lên `main`, hoặc vào tab **Actions → CI/CD → Run workflow**. Xem kết quả từng bước trong tab Actions.

## Vận hành

| Việc | Cách làm |
|---|---|
| Deploy | Merge hoặc push vào `main`. Commit chỉ sửa `docs/`, `*.md` hoặc `testing-api/` thì không deploy |
| Thêm migration | `dotnet ef migrations add ...` ở local, commit kèm code. Pipeline tự migrate. Quên tạo migration thì job `build` fail ở bước *Kiểm tra migration còn thiếu* |
| Rollback | Tab Actions → mở lần chạy thành công trước đó → **Re-run all jobs** (deploy lại đúng commit đó). Hoặc `git revert` rồi push. Migration **không** tự rollback |
| Đổi biến môi trường (DB password, JWT, CORS...) | Sửa trên Lambda `shopeemini-api`, rồi chạy lại `.\ci\setup-cicd.ps1` để migrator nhận theo |
| Xem log migrate | Output của bước *Migrate database*, hoặc CloudWatch `/aws/lambda/shopeemini-migrator` |
| Đổi URL API (tạo lại API Gateway) | Sửa `API_BASE_URL` ở đầu file workflow |

## Lỗi thường gặp

| Hiện tượng | Nguyên nhân / cách xử lý |
|---|---|
| `Could not assume role with OIDC: Not authorized to perform sts:AssumeRoleWithWebIdentity` | `sub` trong trust policy không khớp với `sub` GitHub gửi. Hay gặp nhất: repo bật immutable subject (`owner@<id>/repo@<id>`) mà trust policy dùng dạng cũ (xem bước B.5). Ngoài ra: workflow chạy từ nhánh khác `main`, hoặc sai ARN trong `AWS_DEPLOY_ROLE_ARN` |
| `AccessDeniedException ... lambda:UpdateFunctionCode` | Tên function trong workflow khác tên trong policy của role. Chạy lại `setup-cicd.ps1` với đúng tên |
| `ResourceNotFoundException: shopeemini-migrator` | Chưa chạy `setup-cicd.ps1` |
| Bước Migrate database báo `FunctionError` hoặc timeout | Đọc log in ngay dưới bước đó. Hay gặp: migration lỗi SQL, hoặc migrator thiếu biến môi trường (chạy lại setup) |
| Smoke test fail nhưng migrate OK | Xem CloudWatch `/aws/lambda/shopeemini-api`. Rollback bằng Re-run lần chạy cũ |
| Bước kiểm tra migration fail | Model đã đổi mà chưa có migration: chạy `dotnet ef migrations add <Tên>` rồi commit |

## Lưu ý runtime .NET 8

Lambda `dotnet8` đã hết hỗ trợ (10/11/2026). Theo chính sách runtime của AWS, sau ngày đó Lambda sẽ lần lượt **chặn tạo** function mới rồi **chặn cập nhật** function dùng runtime này (thường cách ngày hết hỗ trợ khoảng 30 và 60 ngày; xem ngày chính xác trong bảng runtime của AWS Lambda). Khi bị chặn cập nhật, bước `update-function-code` của pipeline sẽ fail. Việc cần làm tiếp: nâng project lên `net10.0` và đổi runtime của cả 2 function sang `dotnet10`.
