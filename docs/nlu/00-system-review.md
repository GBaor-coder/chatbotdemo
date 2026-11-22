# NLU Phase 0 - System Review

## 1. Luồng chat thật hiện tại

Luồng code thực tế là:

1. `ChatHub.StreamChat` nhận `{ sessionId, message }`, đọc `tenant_id`/`userId` từ JWT claims và gọi orchestrator; `StreamChatRequest` không nhận tenant/user từ client (`backend-dotnet/Hubs/ChatHub.cs:21-36`, `backend-dotnet/Models/StreamChatRequest.cs`).
2. Orchestrator kiểm tra message, tenant, giới hạn stream theo session, rồi resolve session và lưu tin nhắn user bằng Dapper (`backend-dotnet/Services/ChatOrchestrator.cs:53-94`, `backend-dotnet/Services/ChatService.cs:44-68`).
3. Structured query được gọi trước retrieval. Implementation tuyển sinh phát hiện điểm chuẩn, học phí, phương thức và lịch bằng rule chuỗi ký tự trong `.NET` (`backend-dotnet/Services/ChatOrchestrator.cs:96-108`, `backend-dotnet/Services/AdmissionStructuredQueryService.cs:9-36`).
4. Retrieval gọi Python tại `POST /api/v1/retrieval/search` bằng `IRetrievalClient`, thêm `tenant_id` vào filters, truyền `RETRIEVAL_MIN_SCORE` và top-k 5 (`backend-dotnet/Services/RetrievalClient.cs:19-41`, `backend-dotnet/Services/ChatOrchestrator.cs:110-124`).
5. Guardrail từ chối khi không có chunk đạt `GUARDRAIL_MIN_SCORE` và không có structured result; thông báo từ cấu hình (`backend-dotnet/Services/Guardrail.cs:11-32`, `backend-dotnet/Services/ChatOrchestrator.cs:125-145`).
6. Nếu không từ chối, `.NET` dựng prompt và stream LLM 9Router, rồi gửi các event `token|citations|done|error` và lưu assistant message/citations (`backend-dotnet/Services/ChatOrchestrator.cs:147-201`, `backend-dotnet/Models/ChatEvent.cs:5-27`).

Luồng này gần khớp PLAN/architecture: lưu user trước truy vấn, structured trước retrieval, guardrail, stream và lưu assistant đều thuộc `.NET`. Lệch chính là chưa có lịch sử gần nhất trong orchestrator: `IChatStore` chỉ có ensure-session/save/history cho controller; chưa có API riêng để NLU lấy `recentTurns` (`backend-dotnet/Services/IChatStore.cs:3-7`, `backend-dotnet/Services/ChatService.cs:71-82`).

## 2. Điểm cắm NLU

- Điểm cắm chính xác: trong `ChatOrchestrator.StreamChat`, ngay sau `SaveMessageAsync` user thành công và trước `AdmissionStructuredQueryService.QueryAsync` / retrieval (`backend-dotnet/Services/ChatOrchestrator.cs:94-123`).
- Điều kiện giữ hành vi cũ: đặt sau cờ `NLU_ENABLED=false`; `NLU_ENABLED=true` mới gọi NLU.
- Dữ liệu sẵn có: raw message, `tenantId`, `userId`, `sessionId`, tenant config, service Dapper, structured/retrieval/LLM abstractions.
- Lịch sử chưa sẵn có cho orchestrator. Cần thêm một truy vấn `.NET` đọc tối đa `history_turns` lượt gần nhất từ `chat_messages`, cắt ngắn assistant, và không thêm tenant scope; nguồn tenant vẫn từ claim JWT.
- Tenant config hiện được lưu trong `tenants.config` JSONB seed ở `database/init.sql:84-114`; code chưa có adapter đọc cấu hình NLU. Câu từ chối hiện được đọc trực tiếp bằng biến môi trường `GUARDRAIL_REFUSAL_MESSAGE`, còn seed tenant có `refusal_message` (`backend-dotnet/Services/Guardrail.cs:11-18`, `database/init.sql:84-114`).

## 3. Lệch/mâu thuẫn đã xác nhận

| Mục | Tài liệu | Code thực tế | Kết luận |
|---|---|---|---|
| Route retrieval | PLAN đôi lúc ghi `/api/v1/retrieval-search` ở luồng chat/DoD; phần contract ghi `/api/v1/retrieval/search` (`PLAN.md:159`, `PLAN.md:306`) | Thực tế `.NET` dùng `POST /api/v1/retrieval/search` (`backend-dotnet/Services/RetrievalClient.cs:36`) | Route chính thức là `/api/v1/retrieval/search`; cần sửa sai lệch tài liệu. |
| Filter không hợp lệ | PLAN ghi hai nơi: mục API 422; `docs/analysis` ghi `/search` filter lạ 400; docs cũ còn nhắc 400/422 | Python trả `422` cho cả thiếu `tenant_id` và filter ngoài whitelist (`ai-service/app/main.py:154-180`, `ai-service/app/database.py:141-151`) | Contract runtime là 422; tài liệu lỗi có 400/422 cần thống nhất. |
| OpenAI package ở .NET | `architecture.md:13` ghi kết nối bằng OpenAI-compatible SDK (`openai` package) từ .NET | `.NET` tự gọi HTTP SSE bằng `HttpClient` đến `{LLM_BASE_URL}/chat/completions`; không có package `openai` (`backend-dotnet/Services/LlmClient.cs:10-36`) | Đây là sai chỉ trong tài liệu kiến trúc; Python không thêm/openai. |
| Bảng lịch tuyển sinh | PLAN nói structured có thể xử lý "lịch tuyển sinh" | `majors`, `admission_scores`, `tuition_scholarships`, `admission_methods` tồn tại; không có bảng lịch; `QuerySchedule()` trả chuỗi lịch 2026 hard-code (`backend-dotnet/Services/AdmissionStructuredQueryService.cs:100-107`, `database/init.sql:50-79`) | NLU route `admission_schedule` phải theo kế hoạch semantic nếu không có bảng/domain được seed, không được coi structured chính thức. |
| Domain không có tenant_id | PLAN/Q1 đã nhiều tenant chung DB | `majors`, `admission_scores`, `tuition_scholarships`, `admission_methods` không có `tenant_id`; chỉ platform/tài liệu và chat có tenant scope (`database/init.sql:50-79`) | Entity validation ngành bằng Dapper không thể cô lập tenant nếu catalog thật vẫn dùng các bảng này. Entity ngoài catalog phải bị bỏ; phần tenant phải được quyết định trước khi validate tenant-specific ngành. |
| Migration | PLAN dự kiến `database/migrations/01_platform.sql`, `02_admissions_domain.sql` | Repo không có thư mục `database/migrations`; schema thực chỉ nằm trong `database/init.sql` | Không tạo migration mới trong Phase 0/Phase 2 nếu chưa được duyệt. |

## 4. Whitelist filter và tenant

Python whitelist chính xác gồm `tenant_id`, `doc_type`, `document_status`, `metadata` (`ai-service/app/database.py:9-14`). `metadata` hỗ trợ một cấp bằng `kc.metadata ->> key = value` (`ai-service/app/database.py:173-176`). `.NET` luôn thêm `tenant_id` từ tham số claim-scoped; NLU không được nhận thêm/chỉnh tenantId. Chỉ `metadata.year` và các khóa whitelist mới được phép đẩy từ filter hint.

## 5. Mẫu cấu hình hiện tại

Các biến guardrail/retrieval thực tế là `GUARDRAIL_MIN_SCORE` và `RETRIEVAL_MIN_SCORE`; code cũng có fallback nhưng tài liệu yêu cầu không hard-code ngưỡng mới (`.env.example:33`, `docker-compose.yml:56-58`, `backend-dotnet/Services/ChatOrchestrator.cs:121`, `backend-dotnet/Services/Guardrail.cs:15`).

NLU chưa có cấu hình trong `.env.example`, compose hoặc tenant config. Q5/Q8 chưa được giải quyết trong tài liệu:

- Q5: 9Router/model/preflight thật có phụ thuộc người dùng cung cấp thông tin và key thật. Hiện `.env.example` đặt mẫu host/model; verification trước đó ghi `Preflight PASS` với model chạy thực tế nhưng không xác nhận quyết định production.
- Q8: auth cuối dùng JWT dev; IDOR history đã kiểm tra tenant ở code nhưng tenant/user chéo claim/auth cần quyết định xác thực thật.

## 6. Trạng thái câu hỏi mở và tác động

- Q5 chặn preflight LLM fallback: chưa chạy LLM fallback NLU/JSON schema trước khi có thông tin khai triển thật; rule engine và bài kiểm chứng offline có thể làm song song.
- Q8 xác thực: trước khi kiểm chứng entity theo tenant và IDOR, cần xác nhận claim/user thật; không được dùng NLU để thay đổi scope.
- Q1 đã trả lời theo nhiều tenant chung DB. Vì domain catalog không tenantized, entity NLU phải tránh trừu tượng hóa tenant từ bảng domain hoặc phải có quyết định riêng trước khi giới hạn ngành theo tenant.

## 7. R1/R2/R3/locked_decisions

- Không tìm thấy định nghĩa R1/R2/R3 hoặc `locked_decisions` trong `.kilocode/rules/architecture.md`, chỉ thấy các tài liệu PLAN/CHANGELOG nhắc tên R1/R2/R3 và quy trình.
- Trong PLAN, R1 gắn "bằng chứng chạy thật", R2 gắn bí mật, R3 gắn ranh giới sửa đổi (`PLAN.md:230`, `PLAN.md:262-267`).
- Do không tìm thấy định nghĩa chính thức, theo luật Phase 0 coi **A4 là vùng cho phép**.

## 8. Bằng chứng đọc và chạy

Các lệnh/kiểm tra đã thực hiện:

```text
trail ask "NLU integration..." --source
KẾT QUẢ: trail không có nodes; chuyển sang đọc source.

rg -n "retrieval[-_/]|SearchAsync|filters|FILTER_NOT_ALLOWED" ai-service backend-dotnet
KẾT QUẢ: route runtime duy nhất là /api/v1/retrieval/search.

rg -n "R1|R2|R3|locked_decisions|Q5|Q8|retrieval-search|retrieval/search" PLAN.md docs .kilocode
KẾT QUẢ: tài liệu nhắc R1/R2/R3 nhưng không có định nghĩa/khối locked_decisions.

rg -n "FILTER_WHITELIST" ai-service/app/database.py
KẾT QUẢ: {tenant_id, doc_type, document_status, metadata}.
```

Không sửa code hoặc tài liệu ngoài `docs/nlu/00-system-review.md` trong Phase 0.
