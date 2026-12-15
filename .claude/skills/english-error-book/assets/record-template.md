---
id: "{{id}}"
type: "{{type}}"
created_at: "{{created_at}}"
updated_at: "{{updated_at}}"
first_wrong_at: "{{first_wrong_at}}"
last_wrong_at: "{{last_wrong_at}}"
wrong_count: 1
latest_wrong_answer: "{{latest_wrong_answer}}"
correct_answer: "{{correct_answer}}"
answer_status: "{{answer_status}}"
primary_error: "{{primary_error}}"
error_types: ["{{error_type}}"]
knowledge_points: ["{{knowledge_point}}"]
source: "{{source}}"
origin: "{{origin}}"
related_ids: []
review_count: 0
review_correct_count: 0
last_reviewed_at: null
last_review_result: null
---

# {{id}}

## 原题

### 阅读文章

{{passage}}

### 题干

{{stem}}

### 选项

{{options}}

## 错误记录

| 错误时间 | 错误答案 | 当时正确答案 | 答案依据 | 备注 |
| --- | --- | --- | --- | --- |
| {{first_wrong_at}} | {{latest_wrong_answer}} | {{correct_answer}} | {{answer_status}} | {{attempt_note}} |

## 错因分析

- 直接问题：{{observed_issue}}
- 可能原因：{{possible_cause}}
- 干扰点：{{trap}}

## 讲解

### 正确答案

{{answer_explanation}}

### 规则或原文证据

{{rule_or_evidence}}

### 错误答案分析

{{wrong_answer_analysis}}

### 正确表达或译文

{{correct_expression_or_translation}}

## 知识点与复习提示

- 知识点：{{knowledge_points_text}}
- 复习提示：{{review_tip}}

## 复习记录

| 复习时间 | 练习与尝试 ID、题号 | 结果 | 作答 | 备注 |
| --- | --- | --- | --- | --- |
