# Deploy backend lên AWS bằng tay (AWS Console)

Tài liệu này dựng **cùng một hạ tầng** với [template.yaml](../template.yaml), nhưng bạn tự bấm từng bước trên AWS Console để hiểu mỗi thành phần làm gì. Khi đã hiểu, có thể quay lại cách tự động trong [AWS_DEPLOY_BACKEND.md](AWS_DEPLOY_BACKEND.md).

Region dùng xuyên suốt: **ap-southeast-1 (Singapore)**. Luôn kiểm tra góc trên bên phải Console đang là *Asia Pacific (Singapore)* trước khi tạo bất cứ thứ gì: tạo nhầm region là lỗi hay gặp nhất.

---

## 0. Bức tranh tổng thể

```
Postman / FE local
      │ HTTPS
      ▼
API Gateway (REST API "shopeemini-api", stage dev)        ← Bước 8
      │  route /{proxy+} ANY, Lambda proxy integration
      ▼
┌──────────────────── default VPC ──────────────────────────────────┐
│ Lambda "shopeemini-api" (.NET 8, arm64)            ← Bước 6, 7     │
│   SG: shopeemini-lambda-sg                         ← Bước 1        │
│      │ cổng 5432                                                   │
│      ▼                                                             │
│   RDS PostgreSQL "shopeemini-db"                   ← Bước 2, 3     │
│   SG: shopeemini-db-sg (chỉ nhận 5432 từ lambda-sg)                │
│                                                                    │
│   Lambda ──► S3 Gateway Endpoint ──► S3 bucket hóa đơn ← Bước 4, 5 │
└────────────────────────────────────────────────────────────────────┘
```

Vì sao lại cần từng thứ:

| Thành phần | Vai trò |
|---|---|
| **Lambda** | Chạy nguyên app ASP.NET Core. Gói `Amazon.Lambda.AspNetCoreServer.Hosting` (dòng `AddAWSLambdaHosting` trong `Program.cs`) chuyển event của API Gateway thành HTTP request bình thường, nên controller không phải sửa gì |
| **API Gateway** | Cho Lambda một URL HTTPS public. Lambda tự nó không nhận request HTTP |
| **RDS** | PostgreSQL thật thay cho container Docker ở local |
| **VPC + Security Group** | RDS không được mở ra internet; chỉ Lambda (nằm cùng VPC) được nối vào. Security group là "tường lửa" theo từng tài nguyên |
| **S3 bucket** | Ổ đĩa của Lambda chỉ đọc, nên hóa đơn JSON ghi lên S3 thay vì `App_Data/invoices` |
| **S3 Gateway Endpoint** | Lambda nằm trong VPC thì **mất internet**, kể cả đường tới S3. Endpoint này mở đường riêng tới S3, miễn phí (thay vì NAT Gateway ~35 USD/tháng) |
| **IAM role** | "Giấy phép" của Lambda: được ghi log, được tạo network interface trong VPC, được ghi vào bucket |

Tên dùng trong tài liệu (bạn có thể đổi, nhưng nhớ đổi đồng bộ):

| Thứ | Tên |
|---|---|
| Security group của Lambda | `shopeemini-lambda-sg` |
| Security group của DB | `shopeemini-db-sg` |
| RDS instance | `shopeemini-db` |
| Database bên trong | `shopee_mini` |
| S3 bucket | `shopeemini-invoices-<chuỗi riêng của bạn>` (tên bucket phải duy nhất toàn cầu) |
| IAM role | `shopeemini-lambda-role` |
| Lambda function | `shopeemini-api` |
| API Gateway | `shopeemini-api`, stage `dev` |

### Chuẩn bị 2 bí mật

Chạy trong PowerShell, rồi lưu kết quả vào trình quản lý mật khẩu (**không** lưu vào repo):

```powershell
# Mật khẩu DB: 24 ký tự chữ + số (tránh ký tự đặc biệt làm hỏng connection string)
-join ((48..57) + (65..90) + (97..122) | Get-Random -Count 24 | ForEach-Object { [char]$_ })

# JWT signing key: 48 byte ngẫu nhiên, base64. KHÁC với key trong appsettings.json (key đó đã public trên GitHub)
$b = New-Object byte[] 48; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); [Convert]::ToBase64String($b)
```

---

## Bước 1. Tạo 2 Security Group

Console → **EC2** → menu trái **Network & Security → Security Groups** → **Create security group**.

**1a. `shopeemini-lambda-sg`**
- Name / Description: `shopeemini-lambda-sg`
- VPC: default VPC
- Inbound rules: **để trống** (không ai cần gọi vào Lambda qua mạng; API Gateway gọi Lambda qua API của AWS, không qua VPC)
- Outbound: giữ mặc định (All traffic)
- **Create**

**1b. `shopeemini-db-sg`**
- Name / Description: `shopeemini-db-sg`, VPC: default VPC
- Inbound rules → **Add rule** hai lần:

| Type | Source | Ý nghĩa |
|---|---|---|
| PostgreSQL (5432) | Custom → chọn `shopeemini-lambda-sg` | Lambda được nối DB |
| PostgreSQL (5432) | **My IP** | **Tạm thời**, để máy bạn chạy migration ở Bước 3. Sẽ xóa ở Bước 10 |

> Điểm đáng hiểu: source là **một security group** chứ không phải dải IP. Nghĩa là "bất kỳ thứ gì gắn `shopeemini-lambda-sg`" được vào, dù Lambda đổi IP liên tục.

---

## Bước 2. Tạo RDS PostgreSQL

Console → **RDS** → **Create database**.

| Mục | Chọn |
|---|---|
| Creation method | **Full configuration** (hoặc *Standard create*) |
| Engine | **PostgreSQL**, version **17.x** mới nhất |
| Templates | **Free tier** nếu có, không thì **Dev/Test** |
| Availability | **Single-AZ** (1 instance) |
| DB instance identifier | `shopeemini-db` |
| Master username | `shopeeadmin` (không dùng `postgres`/`admin`) |
| Credentials management | **Self managed**, dán mật khẩu DB đã tạo ở Bước 0 |
| Instance class | Burstable → **db.t4g.micro** |
| Storage | gp3, **20 GiB**, tắt *Storage autoscaling* |
| Compute resource | Don't connect to an EC2 compute resource |
| VPC | default VPC |
| DB subnet group | default (hoặc để Console tự tạo) |
| **Public access** | **Yes**: tạm thời, để migrate từ máy bạn |
| VPC security group | Choose existing → **chỉ** `shopeemini-db-sg` (bỏ `default`) |
| Monitoring | Tắt Performance Insights và Enhanced monitoring (tiết kiệm) |
| **Additional configuration → Initial database name** | **`shopee_mini`**. Quên ô này thì RDS chỉ có DB `postgres`, app sẽ báo lỗi "database does not exist" |
| Backup retention | 1 day |
| Deletion protection | Tắt (để học, xóa cho dễ) |

**Create database** → chờ 5–10 phút đến khi Status = **Available**. Mở instance, copy **Endpoint** (dạng `shopeemini-db.xxxx.ap-southeast-1.rds.amazonaws.com`).

---

## Bước 3. Migrate + seed từ máy local

Lambda **không** tự migrate (mỗi lần khởi động mà migrate thì chậm và dễ đụng nhau), nên ta tạo bảng một lần từ máy mình. `Program.cs` có chế độ `--migrate-only`: chạy migration + seed rồi thoát, không mở web server.

Trong thư mục `back-end/`:

```powershell
$env:ConnectionStrings__Default = "Host=<ENDPOINT>;Port=5432;Database=shopee_mini;Username=shopeeadmin;Password=<MẬT KHẨU DB>;SSL Mode=Require;Timeout=30"
$env:ASPNETCORE_ENVIRONMENT = "Production"
dotnet run --project ShopeeMiniBackEnd/ShopeeMini.API/ShopeeMini.API.csproj --no-launch-profile -- --migrate-only
Remove-Item Env:ConnectionStrings__Default, Env:ASPNETCORE_ENVIRONMENT
```

Thấy dòng `Migration + seed xong, thoát (--migrate-only).` là được. DB giờ có đủ bảng, admin `admin@shopeemini.local` / `Admin@123` và 4 danh mục.

> `ConnectionStrings__Default`: ASP.NET Core đọc biến môi trường và dùng `__` thay cho `:`, nên biến này ghi đè `ConnectionStrings:Default` trong `appsettings.json`. Lambda ở Bước 7 dùng đúng cơ chế này.

Lỗi timeout → kiểm tra Public access = Yes, rule *My IP* trong `shopeemini-db-sg`, và IP máy bạn chưa đổi.

---

## Bước 4. Tạo S3 bucket hóa đơn

Console → **S3** → **Create bucket**.
- Bucket type: General purpose
- Name: `shopeemini-invoices-<chuỗi riêng>` (chữ thường, số, gạch ngang)
- Block all public access: **bật** (mặc định)
- Default encryption: SSE-S3 (mặc định)
- **Create bucket**

App tự chọn writer theo cấu hình: có `InvoiceStorage__Bucket` thì ghi S3 (`S3InvoiceJsonWriter`), không có thì ghi ổ đĩa như local (xem `Infrastructure/DependencyInjection.cs`).

---

## Bước 5. Tạo S3 Gateway Endpoint

Console → **VPC** → **Endpoints** → **Create endpoint**.
- Name: `shopeemini-s3`
- Type: **AWS services**
- Service: tìm `s3`, chọn `com.amazonaws.ap-southeast-1.s3` loại **Gateway**
- VPC: default VPC
- Route tables: tick route table của default VPC (thường chỉ có 1, là *Main*)
- Policy: Full access
- **Create endpoint**

> Bỏ bước này thì checkout vẫn trừ kho và tạo đơn thành công, nhưng lúc ghi hóa đơn lên S3 Lambda sẽ treo tới timeout, vì trong VPC không có đường ra S3.

---

## Bước 6. Tạo IAM role cho Lambda

Console → **IAM** → **Roles** → **Create role**.
1. Trusted entity: **AWS service**, Use case: **Lambda** → Next
2. Tick 2 policy có sẵn:
   - `AWSLambdaBasicExecutionRole`: ghi log ra CloudWatch
   - `AWSLambdaVPCAccessExecutionRole`: tạo network interface trong VPC (thiếu cái này thì không gắn Lambda vào VPC được)
3. Role name: `shopeemini-lambda-role` → **Create role**
4. Mở role vừa tạo → **Add permissions → Create inline policy** → tab **JSON**, dán (sửa tên bucket):
   ```json
   {
     "Version": "2012-10-17",
     "Statement": [
       {
         "Effect": "Allow",
         "Action": "s3:PutObject",
         "Resource": "arn:aws:s3:::shopeemini-invoices-<chuỗi riêng>/invoices/*"
       }
     ]
   }
   ```
   Policy name: `shopeemini-invoice-write` → **Create policy**.

> Nguyên tắc *least privilege*: Lambda chỉ được `PutObject` vào đúng thư mục `invoices/` của đúng bucket, không đọc/xóa được gì khác.

---

## Bước 7. Đóng gói code và tạo Lambda

### 7a. Đóng gói

Trong `back-end/` (cần `dotnet tool install -g Amazon.Lambda.Tools` một lần):

```powershell
dotnet lambda package --project-location ShopeeMiniBackEnd/ShopeeMini.API `
  --configuration Release --framework net8.0 --function-architecture arm64 `
  --output-package "$PWD\publish\shopeemini-api.zip"
```

Ra file `publish/shopeemini-api.zip` khoảng 5 MB (thư mục `publish/` đã nằm trong `.gitignore`). Lệnh này về bản chất là `dotnet publish` cho Linux arm64 rồi nén lại.

### 7b. Tạo function

Console → **Lambda** → **Create function**.
- **Author from scratch**
- Function name: `shopeemini-api`
- Runtime: **.NET 8 (C#/F#/PowerShell)**
- Architecture: **arm64** (Graviton, rẻ hơn x86 ~20%; phải khớp `--function-architecture` lúc đóng gói)
- Permissions → Change default execution role → **Use an existing role** → `shopeemini-lambda-role`
- Additional configurations → tick **Enable VPC**:
  - VPC: default VPC
  - Subnets: chọn **ít nhất 2** subnet (2 AZ khác nhau)
  - Security groups: **chỉ** `shopeemini-lambda-sg`
- **Create function** (gắn VPC nên mất ~1 phút)

> Runtime .NET 8 đã bị AWS đánh dấu hết hỗ trợ (10/11/2026). Nếu Console không còn hiện .NET 8 trong danh sách, tạo bằng CLI rồi cấu hình tiếp trên Console:
> ```powershell
> $acct = aws sts get-caller-identity --query Account --output text
> aws lambda create-function --function-name shopeemini-api --runtime dotnet8 --architectures arm64 `
>   --handler ShopeeMini.API --role "arn:aws:iam::${acct}:role/shopeemini-lambda-role" `
>   --zip-file fileb://publish/shopeemini-api.zip --memory-size 1024 --timeout 30
> ```

### 7c. Cấu hình function

Trên trang function:

1. **Code → Upload from → .zip file** → chọn `publish/shopeemini-api.zip` → Save.
2. **Code → Runtime settings → Edit** → Handler: **`ShopeeMini.API`** → Save.
   Với app dùng `AddAWSLambdaHosting`, handler chỉ là **tên assembly**, vì `Program.cs` tự khởi động vòng lặp nhận event của Lambda (khác kiểu cũ `Assembly::Namespace.Class::Method`).
3. **Configuration → General configuration → Edit**: Memory **1024 MB**, Timeout **30 sec** → Save.
   Lambda chia CPU theo RAM; .NET khởi động (cold start) cần CPU, 1024 MB nhanh hơn rõ so với 512. Timeout 30s vì API Gateway REST tự cắt ở 29s.
4. **Configuration → Environment variables → Edit** → thêm:

| Key | Value |
|---|---|
| `ASPNETCORE_ENVIRONMENT` | `Production` |
| `ConnectionStrings__Default` | `Host=<ENDPOINT>;Port=5432;Database=shopee_mini;Username=shopeeadmin;Password=<MẬT KHẨU DB>;SSL Mode=Require;Maximum Pool Size=5;Timeout=15` |
| `Jwt__SigningKey` | JWT key ở Bước 0 |
| `Cors__AllowedOrigins__0` | `http://localhost:3000` |
| `InvoiceStorage__Bucket` | tên bucket ở Bước 4 |
| `Database__MigrateOnStartup` | `false` |

   `Maximum Pool Size=5`: mỗi instance Lambda giữ pool kết nối riêng; nhiều instance × pool lớn sẽ làm đầy giới hạn kết nối của db.t4g.micro.

5. **Configuration → Monitoring and operations tools → Logging configuration**: log group mặc định `/aws/lambda/shopeemini-api`. Vào CloudWatch đặt *Retention* 2 weeks cho log group này để không lưu log mãi.

---

## Bước 8. Tạo API Gateway

Console → **API Gateway** → **Create API** → **REST API → Build**.
- New API, name `shopeemini-api`, endpoint type **Regional** → **Create API**

**Tạo route proxy:**
1. **Create resource** → bật **Proxy resource** → Resource path `/`, Resource name `{proxy+}` → **Create resource**.
   `{proxy+}` khớp mọi đường dẫn (`/api/products`, `/api/orders/1`...): API Gateway không cần biết route nào, ASP.NET Core tự định tuyến.
2. Console tự tạo method **ANY** dưới `/{proxy+}`. Chọn **ANY** → **Edit integration**:
   - Integration type: **Lambda function**
   - **Lambda proxy integration: bật**. Request được chuyển nguyên vẹn (method, header, body, path) dưới dạng event JSON, đúng định dạng mà `LambdaEventSource.RestApi` trong `Program.cs` đọc
   - Lambda function: chọn region ap-southeast-1, `shopeemini-api`
   - **Save**. Console sẽ tự thêm quyền cho API Gateway gọi Lambda (resource-based policy trên Lambda)

**Deploy:**
3. **Deploy API** → Stage: **New stage**, name `dev` → **Deploy**.
   Sửa route mà quên Deploy thì thay đổi không có hiệu lực: đây là lỗi kinh điển của REST API.
4. Copy **Invoke URL**: `https://xxxx.execute-api.ap-southeast-1.amazonaws.com/dev`

(Tùy chọn) Stage `dev` → **Stage details / Default method throttling**: Rate 50, Burst 100, để không ai spam làm Lambda chạy tốn tiền.

---

## Bước 9. Kiểm tra

```powershell
$api = "https://xxxx.execute-api.ap-southeast-1.amazonaws.com/dev"

Invoke-RestMethod "$api/api/categories"           # lần đầu chậm 3–6s (cold start), sau đó nhanh

$login = Invoke-RestMethod "$api/api/auth/login" -Method Post -ContentType "application/json" `
  -Body '{"email":"admin@shopeemini.local","password":"Admin@123"}'
$token = $login.data.accessToken

Invoke-RestMethod "$api/api/users/me" -Headers @{ Authorization = "Bearer $token" }
```

Lỗi gì thì xem log: **CloudWatch → Log groups → `/aws/lambda/shopeemini-api`** → log stream mới nhất. Exception của app (Serilog) nằm ở đây.

Đăng nhập được rồi thì **đổi mật khẩu admin ngay** (`Admin@123` có trong source code):
```powershell
Invoke-RestMethod "$api/api/users/me/password" -Method Put -ContentType "application/json" `
  -Headers @{ Authorization = "Bearer $token" } -Body '{"currentPassword":"Admin@123","newPassword":"<mật khẩu mới>"}'
```

---

## Bước 10. Đóng DB lại

Đã migrate xong, máy bạn không cần nối DB nữa:
1. **RDS** → `shopeemini-db` → **Modify** → Connectivity → Additional configuration → **Not publicly accessible** → Continue → **Apply immediately**.
2. **EC2 → Security Groups** → `shopeemini-db-sg` → Edit inbound rules → **xóa rule My IP**, chỉ giữ rule từ `shopeemini-lambda-sg`.

Gọi lại API ở Bước 9 để chắc Lambda vẫn nối DB bình thường.

Lần sau có migration mới: làm ngược lại (bật Public access + thêm rule My IP) → Bước 3 → đóng lại.

---

## Bước 11. Deploy lại khi sửa code

> Đã có CI/CD: push vào `main` là GitHub Actions tự đóng gói, migrate DB và cập nhật Lambda. Xem [CICD.md](CICD.md). Các bước tay dưới đây chỉ dùng khi cần deploy không qua GitHub.

1. Đóng gói lại (Bước 7a).
2. Lambda `shopeemini-api` → **Code → Upload from → .zip file** → chọn file mới.
   Hoặc bằng CLI:
   ```powershell
   aws lambda update-function-code --function-name shopeemini-api --zip-file fileb://publish/shopeemini-api.zip
   ```

Không cần đụng API Gateway: nó chỉ trỏ tới function, function thay code thì request sau chạy code mới.

---

## Đối chiếu với template.yaml

Mỗi bước tay tương ứng một resource trong [template.yaml](../template.yaml). Đọc template sau khi làm tay sẽ thấy nó chỉ là các bước trên viết thành code:

| Bước tay | Resource trong template |
|---|---|
| 1 | `LambdaSecurityGroup`, `DbSecurityGroup`, `DbAdminIngress` |
| 2 | `DbSubnetGroup`, `Database` |
| 3 | *(không có, `deploy-backend.ps1 -Migrate`)* |
| 4 | `InvoiceBucket` |
| 5 | `S3GatewayEndpoint` |
| 6 | SAM tự sinh role từ `Policies: S3WritePolicy` + `VpcConfig` |
| 7 | `ApiFunction`, `ApiLogGroup` |
| 8 | `Api` + `Events.Proxy` của `ApiFunction` (SAM tự sinh resource, method, permission, deployment, stage) |

---

## Dọn dẹp (xóa hết)

Xóa theo thứ tự này để không vướng phụ thuộc:

1. **API Gateway** → `shopeemini-api` → Delete.
2. **Lambda** → `shopeemini-api` → Delete. Network interface của Lambda trong VPC được AWS gỡ dần, có thể mất **tới 20–40 phút**; trong lúc đó xóa `shopeemini-lambda-sg` sẽ báo "has a dependent object", cứ chờ rồi thử lại.
3. **RDS** → `shopeemini-db` → Actions → Delete → bỏ tick *Create final snapshot* (nếu không cần giữ dữ liệu) → xác nhận. Nếu RDS còn tự tạo snapshot/automated backup, xóa ở **Snapshots**.
4. **S3** → bucket hóa đơn → **Empty** → **Delete**.
5. **VPC → Endpoints** → `shopeemini-s3` → Delete.
6. **EC2 → Security Groups** → xóa `shopeemini-db-sg` trước (nó tham chiếu `shopeemini-lambda-sg`), rồi `shopeemini-lambda-sg`.
7. **IAM → Roles** → `shopeemini-lambda-role` → Delete.
8. **CloudWatch → Log groups** → `/aws/lambda/shopeemini-api` → Delete.

---

## Lỗi thường gặp

| Hiện tượng | Nguyên nhân |
|---|---|
| `{"message":"Missing Authentication Token"}` | Gọi sai path (thiếu `/dev`, hoặc gọi `/` vì chỉ có `/{proxy+}`), hoặc quên **Deploy API** |
| `{"message":"Internal server error"}` | Lambda crash: xem CloudWatch. Hay gặp: sai handler, sai architecture (đóng gói x86 nhưng function arm64), thiếu biến môi trường |
| 504 sau ~29 giây | Lambda không nối được RDS: thiếu rule 5432 từ `shopeemini-lambda-sg`, hoặc Lambda chưa gắn VPC/SG đúng |
| `database "shopee_mini" does not exist` | Quên *Initial database name* ở Bước 2; tạo DB bằng tay hoặc tạo lại instance |
| `relation "..." does not exist` | Chưa chạy Bước 3 (migration) |
| Checkout chậm rồi lỗi | Thiếu S3 Gateway Endpoint (Bước 5) hoặc thiếu inline policy S3 (Bước 6) |
| Tạo function báo lỗi về VPC / EC2 permission | Role thiếu `AWSLambdaVPCAccessExecutionRole` |
| 401 với token cũ | JWT key trên Lambda khác key lúc phát token (ví dụ token lấy từ server local) |
