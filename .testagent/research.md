# 项目记忆回归范围

九项评审记录在 docs/PLAN.md 的第二轮评审表。现有 xUnit 测试通过 GuanfuTestHost 使用 SQLite，另有 tests/verify.sh 验证 REST 和 HTTP MCP。
复核前 121 个记忆相关测试通过。分叉测试只比对第二父版本的 ID，未在独立目标库读取该版本。迁移前后的来源摘录、历史版本和已确认内容需要通过实际读入口验证。
