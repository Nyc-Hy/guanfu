# 验证计划

1. 核对取消勾选和共享目录、指纹、来源去重、版本理由、双亲谱系、包大小、读取归属、正文出处和截断各自的回归测试。
2. 验证分叉后迁移到独立库，能读取两个父版本；验证快进、重导和后续修订。检查旧包和历史数据的兼容性。
3. 运行记忆专项和仓库完整验收，记录实际结果。

| 验收项 | 回归用例 |
| --- | --- |
| 取消勾选和共享目录 | `MemorySourceServiceTests.收录时取消勾选的片段_同步不再自己收_重新勾上才收` |
| 预览绑定包和目标 | `MemoryPackageServiceTests.预览的指纹绑住包和项目_换个包或换个项目就不认` |
| 新机重新接入 | `MemorySourceServiceTests.换机后重新接入同一份笔记_挂回已有的记忆_不再建一条` |
| 逐版修订理由 | `MemoryPackageServiceTests.导入之后每一版的修订理由各是各的` |
| 合并历史迁移 | `MemoryPackageServiceTests.分叉合并的第二父版本跟着包走_再迁一次还追得到` |
| 包的解压上限 | `MemoryPackageFormatTests.导出端先量解压之后的体积_超了就不生成` |
| 读取所属任务 | `MemoryObservabilityTests.按活取上下文_读取记录算在那个活头上_不拿会话正持有的顶替` |
| 版本出处 | `MemoryMcpToolsTests.读正文带得出处_只有相对位置_没有本机绝对路径` |
| 索引截断 | `MemoryServiceTests.上下文索引里_被引用的旧条目不遮住_还有没带上的` |
