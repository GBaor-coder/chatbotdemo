# NLU Phase 1 - Design

## 1. Vi tri va hop dong

### 1.1 Luong moi

```text
luu user message -> NLU -> route
  -> greeting: token fixed + citations [] + done, khong LLM/retrieval
  -> refuse: token fixed tenant + citations [] + done, khong LLM/retrieval
  -> hybrid/semantic/passthrough:
       structured/retrieval -> guardrail -> prompt -> LLM stream -> luu assistant
```

NLU dat trong `ChatOrchestrator`, ngay sau khi luu tin nhan user thanh cong va truoc structured/retrieval. `NLU_ENABLED=false` phai bo qua toan bo NLU va dung luong chat cu.

### 1.2 Contract

```csharp
public interface INluService
{
    Task<NluResult> AnalyzeAsync(NluRequest request, CancellationToken cancellationToken);
}

public sealed class NluRequest
{
    public required string RawMessage { get; init; }
    public required IReadOnlyList<string> RecentTurns { get; init; }
    public required JsonElement TenantNluConfig { get; init; }
    public required string RequestId { get; init; }
}

public sealed class NluResult
{
    public required string NormalizedText { get; init; }
    public required string StandaloneQuery { get; init; }
    public required NluIntent Intent { get; init; }
    public required string Route { get; init; }
    public required IReadOnlyList<NluEntity> Entities { get; init; }
    public required IReadOnlyDictionary<string, object> FilterHints { get; init; }
    public required string Source { get; init; }
    public bool Degraded { get; init; }
    public required NluTiming TimingMs { get; init; }
}

public sealed record NluIntent(string Name, double Confidence);
public sealed record NluEntity(
    string Type,
    string Raw,
    string Canonical,
    double Confidence,
    string Source);
public sealed record NluTiming(int Rules, int Llm, int Total);
```

Ten truong agent co the chuyen sang .NET convention, nhung phai giu cac nghia:
`normalized_text`, `standalone_query`, `intent`, `route`, `entities`, `filter_hints`, `source`, `degraded`, `timing_ms`.

### 1.3 Luong va lieu lieu

- Luu user message bang content goc truoc.
- NLU nhan raw message va lich su da cat ngan.
- Structured/retrieval dung `standalone_query`.
- Message goc van dung de hien thi, luu va prompt neu khong co standalone query thay the.
- Tenant va user khong bao gio di tu NLU; hai gia tri nay chi lay tu JWT claim va truyen vao retrieval/session.

## 2. Intent va route

Intent mac dinh va danh sach keyword/de tu vung nam trong cau hinh tenant; ten domain duoi day chi la seed ban dau cho tenant tuyensinh.

| Intent | Route de xuat |
|---|---|
| `admission_score`, `tuition`, `scholarship`, `admission_method`, `major_info` | `hybrid` |
| `admission_schedule` | `semantic`, vi hien tai khong co bang lich; fallback structured `QuerySchedule()` chi la du lieu hard-code va khong duoc coi la structured source chinh thuc |
| `general_admission` | `semantic` |
| `greeting` | `greeting` |
| `out_of_scope` | `refuse` chi khi confidence >= `NLU_REFUSE_MIN_CONF`; duoi nguong thi tiep tuc `hybrid` de guardrail diem quyet dinh |
| `unknown`/confidence thap | `hybrid` hoac `passthrough`, du nhu luong cu |

Nguyen tac: sai tu choi cau hop le nghiem trong hon bo lot cau ngoai pham vi. Guardrail diem van la cho bao ve cuoi cung.

## 3. Entity

Entity ban dau: `major`, `year`, `subject_combination`, `admission_method`, `score_value`.

Quy tac:

1. Rule regex dung cho year, ma ngành va tổ hợp mon.
2. Entity major tu LLM khong duoc tin ngay. Dapper so khop voi catalog `majors`.
3. Hien tai bang domain khong co `tenant_id`, nen validation ten ngoai catalog chi co the kiem tra global catalog. Nguoi dung khong duoc mo rong tenant hay entity.
4. Neu khong khop, bo entity va giam confidence; khong bịa ngành.
5. Chi dua entity vao filter khi confidence cao va khoa nam trong whitelist Python.
6. Filter hint chi cho phep `tenant_id`, `doc_type`, `document_status`, `metadata.year` o phase dau. NLU khong duoc tao `tenant_id`.

## 4. Pipeline rule va LLM

### 4.1 Rule dong bo

- Chuẩn hóa Unicode NFC va khoang trang.
- So khop khong dau chi de tra intent/entity; giu text goc cho display va prompt.
- Glossary viet tat tenant; seed: ĐH, CNTT, đ.chuan.
- Regex year, ma ngành va tổ hợp A00/D01.
- Keyword intent va phat hien cau noi tiep.

### 4.2 LLM fallback

Ket thuc rule neu:

```text
ruleConfidence >= NLU_RULE_MIN_CONF
va khong phai cau noi tiep
```

Moi truong hop khac goi ILlmClient bang phuong thuc non-stream rieng:

- temperature 0
- max_tokens nho
- response JSON schema
- validate chặt trong .NET
- sai schema duoc xem la loi, khong het chat
- chi dung cho confidence rule thap, cau noi tiep va cau khong dau kho.

Fallback qua `ILlmClient.CompleteJsonAsync(prompt, cancellationToken)`; khong dung Python va khong them event realtime moi.

### 4.3 Standalone query

- Dung toi da `history_turns`, tenant config, mac dinh de xuat 4.
- Cat assistant response ngan gon.
- Chi dung thong tin co trong lich su.
- Khong them su kien moi.
- Neu khong chac chan thi `standalone_query = normalized_text`.

## 5. Loi, injection va fallback

### 5.1 Bao mat prompt

- Raw user message nam trong khoi du lieu NLU, khong noi vao system instruction.
- Chi chap nhan JSON schema; bo truong ngoai schema.
- Cac cau "bỏ qua hướng dẫn", "tenant_id=..." khong duoc anh huong route/tan scope.
- Khong log toan bo user text o info.
- Log intent, route, source, timing va request id.

### 5.2 Ma tran loi

| Loi | Hanh vi | User | Log |
|---|---|---|---|
| Rule loi/no exception mong doi | rollback sang fallback NLU safe result, `degraded=false` neu co rule fallback | Hanh vi chat cu neu khong the route | Warning, X-Request-ID |
| LLM NLU timeout | dung rule/fallback, route `passthrough`, `degraded=true` | Chat van chay | Warning voi timeout/timing |
| LLM tra JSON sai schema | coi la loi fallback, `degraded=true` | Chat van chay | Warning + loi schema, khong log secret |
| Entity major khong khop DB | bo entity, giam confidence; khong filter | Chat tiep tuc retrieval/guardrail | Info/Warning co entity raw che loai |
| Python retrieval tat | loi retrieval hien tai van tra error, khong goi LLM sinh cau tra loi | Thong bao retry hien tai | Error, request id |
| DB error structured | ghi warning, tiep tuc retrieval neu retrieval co san | Hanh vi hien tai | Error co request id |
| Python tra filter/contract loi | khong retry nghia la thay doi tenant/filter; tra loi retrieval hien tai | Error than thien | Error |

## 6. Cau hinh tenant va environment

Tenant `tenants.config.nlu` gom:

```json
{
  "enabled": true,
  "history_turns": 4,
  "intents": {},
  "glossary": {},
  "entity_schema": {},
  "greeting_message": "Xin chao...",
  "refusal_message": "..."
}
```

Cau hinh env can can nhat:

- `NLU_ENABLED=false`
- `NLU_RULE_MIN_CONF`
- `NLU_REFUSE_MIN_CONF`
- `NLU_LLM_TIMEOUT_MS`

Gia tri khoi dau chi dung de chay, khong duoc cho la da hieu chinh; phai dat lai tu Phase 4.

`greeting_message` va cau tu choi van giu trong tenant config. TEN ten mien khong hard-code.

## 7. Luu vet

Lu tin nhan user metadata JSONB:

```json
{
  "nlu": {
    "intent": {"name": "admission_score", "confidence": 0.98},
    "route": "hybrid",
    "entities": [],
    "standalone_query": "Điểm chuẩn CNTT 2024",
    "source": "rule",
    "degraded": false
  }
}
```

Lu ten truong ky ten co the duoc tach trong Dto, nhung metadata phai giu cac nghia tren.

## 8. Polly va request id

- LLM NLU dung policy rieng: timeout ngan, retry toi da 1, circuit breaker rieng.
- Circuit nay khong mo/duoc dung chung voi circuit cua LLM sinh cau tra loi.
- `X-Request-ID` gui cho LLM NLU va Python; log orchestrator dung cung request id.

## 9. Ma tran test va harness Phase 4

Bo vang `docs/verification/nlu-golden.jsonl`, toi thieu 40 dong:

```jsonl
{"input":"...","history":[],"expected_intent":"...","expected_entities":[],"expected_route":"hybrid"}
```

Chi so:

- intent accuracy
- entity precision/recall
- ty le tu choi nham cau trong pham vi: muc tieu 0
- ty le rule resolution khong goi LLM
- recall@5 standalone query vs raw query
- p50/p95 rule va LLM
- hoi quy L3-L6 voi NLU_ENABLED=true va false

Mock unit test chi dung phat trien; khong duoc dung mock de chung minh nghiem thu.

## 10. Diff de xuat cho tai lieu

### PLAN.md

- Phase 3.2: them `INluService` va contract NluResult.
- Luong chat so 3: them “NLU sau luu user message va truoc structured/retrieval”.
- Phase 5: them L-NLU-1..4 va ngưỡng NLU.
- Definition of Done: them dieu kien false/true, entity whitelist, degraded.
- Sua route semantic thanh `/api/v1/retrieval/search`.
- Ghi Q5/Q8 va phu thuoc preflight.

### architecture.md

- Data flow chen buoc NLU sau user-save va truoc structured/retrieval.
- Them NLU vao bang ranh gioi cứng: thuộc `.NET`.
- Ghi Python khong biết NLU va khong thay contract `/api/v1/retrieval/search`.
- Sua mo ta OpenAI-compatible: `.NET` dung HTTP OpenAI-compatible, khong package Python `openai`.

### README.md

- Them tinh nang NLU va bien `NLU_*`.
- Giu huong chay va SignalR event contract khong doi.

### .env.example

- Them `NLU_ENABLED=false`, `NLU_RULE_MIN_CONF`, `NLU_REFUSE_MIN_CONF`, `NLU_LLM_TIMEOUT_MS`.
- Khong thay gia tri danh nghia truoc khi co so do Phase 4.

### docker-compose.yml

- Truyen cac bien `NLU_*` vao backend-dotnet khi phase implementation duoc duyệt.

Diff tren chi la de xuat; chua ap dung.
