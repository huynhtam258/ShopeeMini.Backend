# Deploy backend lên AWS (giai đoạn 1: chỉ backend)

> **Hạ tầng đang chạy không dùng tài liệu này.** Stack SAM `shopeemini-be` đã bị xóa (27/11/2026). Hạ tầng hiện tại được dựng tay theo [AWS_DEPLOY_MANUAL.md](AWS_DEPLOY_MANUAL.md) (bản trực quan: [aws-backend-deploy.html](aws-backend-deploy.html)), và deploy tự động bằng GitHub Actions theo **Bước 12** ở đó, chi tiết trong [CICD.md](CICD.md).
>
> Nếu quay lại dùng SAM, pipeline phải sửa theo: function do template tạo tên là `<StackName>-api` (ví dụ `shopeemini-be-api`), không phải `shopeemini-api`. Template cũng chưa có Lambda `shopeemini-migrator`, nên phải thêm vào template hoặc tạo riêng như Bước 12c. Sau đó sửa `API_FUNCTION`, `MIGRATOR_FUNCTION` và `API_BASE_URL` trong workflow, cùng `Resource` trong inline policy của role `shopeemini-github-deploy`.

Giai đoạn này đưa API lên AWS và gọi thẳng qua URL của API Gateway. CloudFront, S3 frontend và Cognito làm ở giai đoạn sau; khi đó backend không cần dựng lại, chỉ thêm phía trước.

```
Postman / curl / FE chạy local
        │ HTTPS
        ▼
API Gateway (REST, stage dev, /{proxy+}, throttle 50 req/s)
        │
┌───────▼──────────────── default VPC ─────────────────────────┐
│ Lambda .NET 8 arm64 (ASP.NET Core nguyên vẹn)                │
│   ├── :5432 ─────────────────────► RDS PostgreSQL 17 (t4g.micro)│
│   └── S3 Gateway Endpoint ───────► S3 bucket hóa đơn          │
└──────────────────────────────────────────────────────────────┘
Log: CloudWatch Logs /aws/lambda/shopeemini-be-api (giữ 14 ngày)
```

Toàn bộ hạ tầng nằm trong [template.yaml](../template.yaml), deploy bằng [deploy-backend.ps1](../deploy-backend.ps1).

---

## 1. Code đã thay đổi so với bản chạy local

| File | Thay đổi | Lý do |
|---|---|---|
| `ShopeeMini.API.csproj` | Thêm `Amazon.Lambda.AspNetCoreServer.Hosting`, `AWSProjectType=Lambda` | Cho ASP.NET Core chạy trong Lambda |
| `ShopeeMini.API.csproj` | Loại `App_Data/**` và `Logs/**` khỏi gói publish | Không đóng hóa đơn và log sinh ra khi chạy local vào gói Lambda |
| `Program.cs` | `AddAWSLambdaHosting(LambdaEventSource.RestApi)` | Chuyển event API Gateway thành HTTP request. Chạy local thì dòng này không làm gì |
| `Program.cs` | Chỉ ghi log ra file khi **không** chạy trên Lambda | Ổ đĩa Lambda chỉ đọc; log console tự vào CloudWatch |
| `Program.cs` | Bỏ `UseHttpsRedirection` trên Lambda | API Gateway chỉ nhận HTTPS |
| `Program.cs` | Cờ `Database:MigrateOnStartup` + chế độ `--migrate-only` | Không migrate ở mỗi cold start; migrate một lần từ máy local |
| `Program.cs` | Rate limiter lấy IP từ `CloudFront-Viewer-Address` nếu có | Chuẩn bị cho giai đoạn đặt CloudFront phía trước |
| `S3InvoiceJsonWriter.cs`, `InvoiceSnapshot.cs` | Ghi hóa đơn lên S3 khi có `InvoiceStorage:Bucket` | `InvoiceJsonWriter` cũ tạo thư mục trên ổ đĩa, sẽ lỗi trên Lambda và làm checkout thất bại |

Chạy local (`dotnet run`) **không thay đổi gì**: vẫn migrate khi khởi động, vẫn ghi log và hóa đơn ra ổ đĩa.

---

## 2. Chuẩn bị (làm một lần)

### 2.1 Tài khoản AWS và quyền truy cập
1. Đăng nhập AWS Console bằng root, bật **MFA** cho root.
2. Vào **IAM → Users → Create user**, ví dụ `tam-dev`, gắn policy `AdministratorAccess` (đủ cho học tập; sau này nên thu hẹp).
3. Vào user đó → **Security credentials → Create access key** → chọn *Command Line Interface*. Lưu Access key ID và Secret.
4. Vào **Billing → Budgets**, tạo budget, ví dụ 20 USD/tháng, có email cảnh báo.

### 2.2 Cài công cụ (PowerShell)
```powershell
winget install Amazon.AWSCLI
winget install Amazon.SAM-CLI
winget install Microsoft.DotNet.SDK.8      # SAM build cho runtime dotnet8 cần .NET 8 SDK
dotnet tool install -g Amazon.Lambda.Tools
```
Mở **cửa sổ PowerShell mới** để PATH được cập nhật, rồi kiểm tra:
```powershell
aws --version; sam --version; dotnet lambda --help | Select-Object -First 1
```

### 2.3 Cấu hình AWS CLI
```powershell
aws configure
# AWS Access Key ID:     <từ bước 2.1>
# AWS Secret Access Key: <từ bước 2.1>
# Default region name:   ap-southeast-1
# Default output format: json

aws sts get-caller-identity   # phải in ra Account và Arn của user tam-dev
```

> Region: script mặc định dùng `ap-southeast-1` (Singapore, gần Việt Nam). Muốn dùng region khác, thêm `-Region <region>` vào **mọi** lệnh `deploy-backend.ps1` và đặt cùng region trong `aws configure`.

Nếu PowerShell chặn chạy script, chạy một lần: `Set-ExecutionPolicy -Scope CurrentUser RemoteSigned`.

---

## 3. Deploy lần đầu

Mọi lệnh chạy trong thư mục `back-end/`.

### Bước 1 — Tạo hạ tầng, mở DB cho IP của bạn
```powershell
.\deploy-backend.ps1 -OpenDbForMigration
```
Script sẽ:
- Tạo file `.deploy-secrets.json` gồm mật khẩu DB và JWT signing key mới. **Hãy sao lưu file này**; nó đã nằm trong `.gitignore`.
- Tự tìm default VPC, các subnet và route table.
- `sam build` rồi `sam deploy` stack `shopeemini-be`.

Lần đầu mất khoảng **10–15 phút**, chủ yếu là chờ tạo RDS. Khi xong, script in ra `API: https://xxxx.execute-api.ap-southeast-1.amazonaws.com/dev`.

### Bước 2 — Migrate và seed database
```powershell
.\deploy-backend.ps1 -Migrate
```
Lệnh này chạy API ở máy bạn với `--migrate-only`, trỏ vào RDS, tạo bảng và seed tài khoản admin `admin@shopeemini.local` / `Admin@123`, rồi thoát.

### Bước 3 — Đóng DB lại
```powershell
.\deploy-backend.ps1
```
RDS chuyển về không public và rule mở cổng 5432 cho IP của bạn bị xóa. Từ đây chỉ Lambda kết nối được DB.

### Bước 4 — Kiểm tra API
```powershell
$api = aws cloudformation describe-stacks --stack-name shopeemini-be --query "Stacks[0].Outputs[?OutputKey=='ApiBaseUrl'].OutputValue" --output text

# Public endpoint
Invoke-RestMethod "$api/api/categories"
Invoke-RestMethod "$api/api/products"

# Đăng nhập admin
$login = Invoke-RestMethod "$api/api/auth/login" -Method Post -ContentType "application/json" `
  -Body '{"email":"admin@shopeemini.local","password":"Admin@123"}'
$token = $login.data.accessToken

# Endpoint cần token
Invoke-RestMethod "$api/api/users/me" -Headers @{ Authorization = "Bearer $token" }
```
**Đổi mật khẩu admin ngay**, vì `Admin@123` nằm trong source code:
```powershell
Invoke-RestMethod "$api/api/users/me/password" -Method Put -ContentType "application/json" `
  -Headers @{ Authorization = "Bearer $token" } -Body '{"currentPassword":"Admin@123","newPassword":"<mật khẩu mới>"}'
```

Muốn test bằng frontend đang chạy local: trong `front-end/.env.local`, đặt `NEXT_PUBLIC_API_BASE_URL=<giá trị $api>` rồi `npm run dev`. CORS đã cho phép `http://localhost:3000`.

Kiểm tra checkout: đặt một đơn, rồi xem hóa đơn đã lên S3 chưa:
```powershell
$bucket = aws cloudformation describe-stacks --stack-name shopeemini-be --query "Stacks[0].Outputs[?OutputKey=='InvoiceBucketName'].OutputValue" --output text
aws s3 ls "s3://$bucket/invoices/"
```

---

## 4. Vận hành hằng ngày

| Việc | Lệnh |
|---|---|
| Deploy lại sau khi sửa code | `.\deploy-backend.ps1` |
| Thêm migration mới | `dotnet ef migrations add ...` như bình thường, rồi chạy 3 lệnh: `-OpenDbForMigration` → `-Migrate` → không tham số |
| Xem log trực tiếp | `sam logs --stack-name shopeemini-be --name ApiFunction --tail` |
| Xem log trên console | CloudWatch → Log groups → `/aws/lambda/shopeemini-be-api` |
| Đổi origin CORS | `.\deploy-backend.ps1 -CorsAllowedOrigin https://dxxxx.cloudfront.net` |

> Script chỉ mở DB khi có `-OpenDbForMigration`. Chạy `.\deploy-backend.ps1` không tham số luôn đóng DB lại.

---

## 5. Chi phí ước tính (lưu lượng nhỏ)

| Dịch vụ | Chi phí |
|---|---|
| RDS db.t4g.micro + 20 GB gp3 | ~15–25 USD/tháng (miễn phí nếu tài khoản còn free tier/credit) |
| Lambda, API Gateway, S3, CloudWatch | gần 0 |
| NAT Gateway | **không dùng**, nhờ S3 Gateway Endpoint |
| Public IPv4 khi `-OpenDbForMigration` | ~0.005 USD/giờ, chỉ trong lúc DB đang mở |

Khi không dùng một thời gian: RDS → *Actions → Stop temporarily*. AWS tự bật lại sau 7 ngày.

### Xóa toàn bộ
```powershell
sam delete --stack-name shopeemini-be --region ap-southeast-1
```
RDS được giữ lại dưới dạng **snapshot**, bucket hóa đơn được **giữ lại** (do `DeletionPolicy`). Nếu muốn mất hẳn, xóa tay hai thứ đó trên console.

---

## 6. Lỗi thường gặp

| Hiện tượng | Nguyên nhân / cách xử lý |
|---|---|
| `sam build` báo không tìm thấy SDK hoặc `dotnet lambda` | Chưa cài .NET 8 SDK hoặc `Amazon.Lambda.Tools`, hoặc chưa mở PowerShell mới |
| Deploy lỗi ở `Database` với `EngineVersion` | Region chưa có bản 17 mặc định. Xem bản có sẵn bằng `aws rds describe-db-engine-versions --engine postgres --query "DBEngineVersions[].EngineVersion"` rồi sửa default của `DbEngineVersion` trong template, ví dụ `17.6` |
| Deploy lỗi ở `S3GatewayEndpoint` ("route already exists") | VPC đã có S3 endpoint; script thường tự phát hiện. Nếu vẫn lỗi, xóa endpoint cũ hoặc sửa script để truyền `CreateS3Endpoint=false` |
| API trả `{"message":"Internal server error"}` | Xem log CloudWatch. Hay gặp nhất: quên bước Migrate (bảng chưa tồn tại) |
| API trả 504 sau ~29 giây | Lambda không kết nối được RDS: kiểm tra security group và việc DB đang ở trạng thái *Available* |
| `-Migrate` báo timeout | DB chưa mở (chạy `-OpenDbForMigration` trước), hoặc IP của bạn đã đổi (chạy lại `-OpenDbForMigration`) |
| Request đầu tiên chậm 2–4 giây | Cold start của .NET, là bình thường |
| Lỗi 429 | Rate limiter của app (100 request/phút/IP) hoặc throttle của API Gateway |

---

## 7. Lưu ý bảo mật

- `.deploy-secrets.json` chứa mật khẩu DB và JWT key. Không commit, không gửi đi.
- Connection string và JWT key đang nằm trong biến môi trường của Lambda (được mã hóa at-rest). Ai có quyền xem Lambda trên console sẽ thấy được. Khi lên production thật, chuyển sang Secrets Manager (cần thêm VPC interface endpoint, khoảng 7–8 USD/tháng).
- `Jwt:SigningKey` trong `appsettings.json` chỉ còn dùng cho local; trên AWS nó bị ghi đè bằng key mới.
- URL API Gateway là public. Giai đoạn CloudFront sẽ thêm header bí mật hoặc WAF để chặn gọi thẳng.

---

## 8. Giai đoạn tiếp theo

1. **Cognito:** backend hiện tự phát hành JWT (`AuthController`, `JwtService`, refresh token trong DB). Chuyển sang Cognito nghĩa là đổi phần `AddJwtBearer` sang validate token của User Pool (Authority + JWKS), map user Cognito (`sub`) vào bảng `Users`, và bỏ hoặc giữ lại các endpoint register/login/refresh. Lambda sẽ cần đọc JWKS từ internet, nên phải có NAT, hoặc để API Gateway Cognito Authorizer validate token thay cho Lambda.
2. **Frontend + CloudFront:** Next.js static export lên S3, CloudFront định tuyến `/*` → S3 và `/api/*` → API Gateway (origin path `/dev`, policy `AllViewerExceptHostHeader`, `CachingDisabled`).
