# 单文件 HTML 练习与结果接口

本规范只定义交互练习、数据嵌入和结果回写。题目设计与教学要求仍遵循 `practice-guide.md`。

## 1. 文件分工

每次出题使用同一个练习 ID 生成：

- `english-error-book/practice/<练习ID>.html`：离线交互练习，包含题目、答案和解析，但提交前不显示答案。
- `english-error-book/practice/<练习ID>-questions.md`：纯题目备份，不含答案、解析或来源 ID。
- `english-error-book/practice/<练习ID>-answers.md`：答案、解析、来源和知识点。
- `english-error-book/practice/<练习ID>-results.json`：在 HTML 中正式提交后导出；未导出前可以不存在。

HTML 是交互层，Markdown 错题记录仍是长期事实来源。不要用 HTML 替代 `records/` 中的原题记录，也不要把浏览器缓存当成复习历史。

## 2. 生成 HTML

复制 `assets/practice-template.html`，用本次练习的 JSON 替换唯一的 `__PRACTICE_DATA_JSON__` 占位符。其他 HTML、CSS 和 JavaScript 保持不变，除非用户明确要求修改界面。

JSON 采用以下结构：

```json
{
  "schema_version": 1,
  "practice_id": "P-20261215-100000-000",
  "generated_at": "2026-12-15T10:00:00+08:00",
  "title": "英语错题变式练习",
  "instructions": "完成全部题目后统一提交。",
  "sections": [
    {
      "kind": "choice",
      "title": "一、选择题",
      "passage": null,
      "questions": [
        {
          "number": 1,
          "type": "choice",
          "stem": "Each of the students ___ required to submit a reading log.",
          "options": [
            {"label": "A", "text": "is"},
            {"label": "B", "text": "are"},
            {"label": "C", "text": "were"},
            {"label": "D", "text": "be"}
          ],
          "accepted_answers": ["A"],
          "case_sensitive": true,
          "explanation": "Each 是主语，谓语使用单数。",
          "source_id": "EM-20261215-090000-000-01",
          "knowledge_points": ["singular-verb"]
        }
      ]
    }
  ]
}
```

### 根字段

| 字段 | 规则 |
| --- | --- |
| `schema_version` | 当前固定为数值 `1` |
| `practice_id` | 与三个练习文件名中的 ID 完全一致 |
| `generated_at` | 带时区的本地 ISO 8601 时间 |
| `title` | 页面标题，不包含答案 |
| `instructions` | 作答说明，不包含答案提示 |
| `sections` | 非空数组，按题目展示顺序排列 |

### 大节字段

| 字段 | 规则 |
| --- | --- |
| `kind` | `choice`、`fill_blank`、`reading` |
| `title` | 与 Markdown 问题文件的大节标题一致 |
| `passage` | 阅读文章字符串；非阅读大节为 `null` |
| `questions` | 非空数组；同一阅读大节共享一篇文章 |

一篇阅读有多个小题时放在同一个 `reading` 大节。不同文章使用不同大节。填空题每个输入框只对应一个独立小题；多空题拆成连续小题，避免部分正确的判定歧义。

### 小题字段

| 字段 | 规则 |
| --- | --- |
| `number` | 从 1 开始连续且全练习唯一的整数 |
| `type` | 与所在大节 `kind` 一致 |
| `stem` | 完整题干，使用纯文本和换行，不使用 HTML |
| `options` | 选择和阅读题的 `{label, text}` 数组；填空题省略 |
| `accepted_answers` | 非空字符串数组；选择题通常只有选项字母，填空题列出全部等价答案 |
| `case_sensitive` | 填空题是否严格区分大小写；选择题固定为 `true` |
| `explanation` | 提交后展示的解析，可含原文证据 |
| `source_id` | 本题直接回写的一个来源错题 ID |
| `knowledge_points` | 字符串数组，与答案文件一致 |

### 安全嵌入

将 JSON 作为 UTF-8 文本放入 `<script type="application/json" id="practice-data">`。序列化后必须把以下字符改成 JSON Unicode 转义，防止题目文本提前闭合脚本：

| 原字符 | 替换为 |
| --- | --- |
| `&` | 反斜杠 + `u0026` |
| `<` | 反斜杠 + `u003c` |
| `>` | 反斜杠 + `u003e` |
| U+2028 | `反斜杠 + u2028` |
| U+2029 | `反斜杠 + u2029` |

不要只替换 `</script>`，不要把未转义的题干拼进 HTML 属性或 JavaScript 字符串。模板负责在渲染时转义正文；生成阶段负责安全嵌入 JSON。

## 3. 页面行为

模板应实现：

- 选择题和阅读题使用单选项，填空题使用文本输入。
- 实时显示已作答数；草稿尝试保存到当前浏览器，保存失败不影响作答。
- 有未答题时先提醒；确认正式提交后才把未答题记为 `unanswered`。
- 正式提交后锁定当次答案，显示总分、逐题判定、答案、解析、知识点和来源 ID。
- 可重做全部或仅重做本轮错题；重做是新尝试，不修改旧尝试。
- 导出全部已提交尝试，不导出纯草稿。
- 无外部脚本、样式、字体、图片或网络请求，可直接离线打开。

答案和解析嵌入 HTML 是为了离线批改，查看源代码仍可找到，不宣称具有防作弊能力。

## 4. 导出结果格式

```json
{
  "schema_version": 1,
  "practice_id": "P-20261215-100000-000",
  "exported_at": "2026-12-15T02:20:00.000Z",
  "attempts": [
    {
      "attempt_id": "P-20261215-100000-000-A1-1781500800000",
      "submitted_at": "2026-12-15T02:18:00.000Z",
      "mode": "full",
      "results": [
        {
          "number": 1,
          "answer": "A",
          "status": "correct",
          "is_correct": true,
          "source_id": "EM-20261215-090000-000-01"
        }
      ]
    }
  ]
}
```

- `attempt_id` 在首次正式提交时生成，之后重复导出保持不变。
- `submitted_at` 使用浏览器实际时间生成的 ISO 字符串；不要改成文件导出时间。
- `mode` 为 `full` 或 `wrong_only`。
- `answer` 保留原始输入；未作答为空字符串。
- `status` 为 `correct`、`wrong`、`unanswered`。
- `is_correct` 只在完全正确时为 `true`。
- `source_id` 必须来自本题数据，导入时还要与答案文件核对。

## 5. 导入与复习回写

用户提供结果 JSON 后：

1. 解析 JSON，检查 `schema_version`、`practice_id`、尝试数组和题号。
2. 找到同 ID 的答案文件和 HTML；任一缺失时暂停回写并报告缺失项。
3. 核对题号与 `source_id`，拒绝把其他练习的结果写入本练习。
4. 按 `attempt_id + number` 去重。同一结果文件重复导入不能增加计数；同一练习的新尝试可以分别计数。
5. `correct` 映射为复习 `correct`；正式提交后的 `wrong` 和 `unanswered` 映射为 `wrong`。
6. 使用 `submitted_at` 作为复习时间，在来源记录中追加复习行，并更新 `review_count`、`review_correct_count`、`last_reviewed_at`、`last_review_result` 和 `updated_at`。
7. 复习行的标识同时记录练习 ID、尝试 ID 和题号，备注记录 `full` 或 `wrong_only`。
8. 汇总实际新增、重复跳过和失败数量。只有实际写入的条目才计入成功，不根据导出文件中的题数直接宣称完成。

只打开 HTML、保存草稿、查看答案或导出空尝试，不产生复习记录。若答案文件后来补充了合理答案，先修正 HTML 和答案文件，再重新批改；已有尝试不要静默改分，应作为新的更正尝试记录。

## 6. 验证要求

每次修改模板后，在独立测试目录生成样例并验证：

- 页面加载无 JavaScript 错误，初始页面不显示答案和解析。
- 三种题型均可作答，大小写与空白规则符合填空题设计。
- 未答提醒、正确/错误判定、错题重做和全部重做可用。
- 窄屏下阅读文章和题目不横向溢出。
- 导出 JSON 的 ID、题号、来源和实际作答一致，重复导出保留尝试 ID。
- 同一结果重复回写被跳过，新尝试不会被误判为重复。
- 页面没有外部网络请求；包含 `<script>` 样式字符串的题干仍按纯文本显示。
