using Guanfu.Application.Contracts;
using Guanfu.Application.Services;
using Guanfu.Domain;

namespace Guanfu.Tests;

/// <summary>
/// 界面文案的约定。
///
/// 这些映射以前散在各个页面里各写一套 —— 度量页写「已规划」「阻塞」，
/// 别的页写「已计划」「受阻」，同一个状态两种说法，人会以为是两个状态。
/// 现在统一到 UiText，这里钉住，别再分叉。
/// </summary>
public class UiTextTests
{
    [Fact]
    public void 标题里已经带了编号就不再前面加一遍()
    {
        // 「REQ-001 REQ-001 订单列表要分页」看着像出了两次同样的东西
        Assert.Equal("REQ-001 订单列表要分页", UiText.TaskRef("REQ-001", "REQ-001 订单列表要分页"));
        Assert.Equal("REQ-002 订单列表要分页", UiText.TaskRef("REQ-002", "订单列表要分页"));
        Assert.Equal("REQ-003", UiText.TaskRef("REQ-003", null));
    }

    [Theory]
    [InlineData(TaskStatus.Draft, "草稿")]
    [InlineData(TaskStatus.DocsReady, "文档就绪")]
    [InlineData(TaskStatus.Planned, "已计划")]
    [InlineData(TaskStatus.InDev, "开发中")]
    [InlineData(TaskStatus.Testing, "测试中")]
    [InlineData(TaskStatus.Review, "评审中")]
    [InlineData(TaskStatus.Done, "已完成")]
    [InlineData(TaskStatus.Blocked, "受阻")]
    [InlineData(TaskStatus.Cancelled, "已取消")]
    public void 任务状态有唯一的中文说法(TaskStatus status, string expected)
    {
        Assert.Equal(expected, UiText.Status(status));
    }

    [Fact]
    public void 每个任务状态都有中文说法()
    {
        // 漏一个枚举值，界面上就会露出代码标识（规矩：界面不许露代码标识）
        foreach (var status in Enum.GetValues<TaskStatus>())
        {
            var text = UiText.Status(status);

            Assert.False(string.IsNullOrWhiteSpace(text));
            Assert.NotEqual(status.ToString(), text);
        }
    }

    [Theory]
    [InlineData("Planned", "已计划")]
    [InlineData("Review", "评审中")]
    [InlineData("Blocked", "受阻")]
    [InlineData("Cancelled", "已取消")]
    public void 字符串形式的状态也认得中文说法(string status, string expected)
    {
        // 度量页拿到的就是枚举名字符串，不能因为走了字符串路径就换个说法
        Assert.Equal(expected, UiText.Status(status));
    }

    [Fact]
    public void 认不出来的状态原样透出而不是瞎编()
    {
        Assert.Equal("??", UiText.Status("??"));
    }

    [Theory]
    [InlineData(TaskStatus.Draft, "wb-status-neutral")]
    [InlineData(TaskStatus.DocsReady, "wb-status-neutral")]
    [InlineData(TaskStatus.Planned, "wb-status-neutral")]
    [InlineData(TaskStatus.InDev, "wb-status-active")]
    [InlineData(TaskStatus.Testing, "wb-status-active")]
    [InlineData(TaskStatus.Review, "wb-status-review")]
    [InlineData(TaskStatus.Done, "wb-status-ok")]
    [InlineData(TaskStatus.Blocked, "wb-status-danger")]
    [InlineData(TaskStatus.Cancelled, "wb-status-muted")]
    public void 任务状态有对应的展示色(TaskStatus status, string expected)
    {
        Assert.Equal(expected, UiText.StatusClass(status));
    }

    [Fact]
    public void 状态色不能为空()
    {
        foreach (var status in Enum.GetValues<TaskStatus>())
        {
            Assert.StartsWith("wb-status-", UiText.StatusClass(status));
        }
    }

    [Fact]
    public void 字符串形式的状态色跟枚举一致()
    {
        foreach (var status in Enum.GetValues<TaskStatus>())
        {
            Assert.Equal(UiText.StatusClass(status), UiText.StatusClass(status.ToString()));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("??")]
    public void 认不出来的状态色退回中性色(string? status)
    {
        Assert.Equal("wb-status-neutral", UiText.StatusClass(status));
    }

    [Fact]
    public void 绝对时间是本地时间到分钟()
    {
        var time = new DateTimeOffset(2026, 11, 29, 8, 0, 7, TimeSpan.FromHours(8));

        var text = UiText.AbsoluteTime(time);

        // 悬浮提示里只该有「日期 时间」：没有 +08:00 的偏移量尾巴，更没有格式化代码
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}$", text);
        Assert.Equal(time.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), text);
    }

    [Fact]
    public void 绝对时间可以精确到秒()
    {
        var time = new DateTimeOffset(2026, 11, 29, 8, 0, 7, TimeSpan.FromHours(8));

        var text = UiText.AbsoluteTime(time, withSeconds: true);

        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$", text);
        Assert.Equal(UiText.AbsoluteTime(time) + ":07", text);
    }

    [Theory]
    [InlineData("status.changed", "wb-ev-blue")]
    [InlineData("artifact.added", "wb-ev-cyan")]
    [InlineData("artifact.updated", "wb-ev-cyan")]
    [InlineData("artifact.deprecated", "wb-ev-amber")]
    [InlineData("artifact.restored", "wb-ev-amber")]
    [InlineData("document.deprecated", "wb-ev-amber")]
    [InlineData("document.restored", "wb-ev-amber")]
    [InlineData("task.handoff", "wb-ev-cyan")]
    [InlineData("task.assigned", "wb-ev-amber")]
    [InlineData("task.schedule_pinned", "wb-ev-amber")]
    [InlineData("review.round_opened", "wb-ev-purple")]
    [InlineData("review.spec_verdict", "wb-ev-purple")]
    [InlineData("test.reported", "wb-ev-green")]
    [InlineData("note", "wb-ev-gray")]
    [InlineData(null, "wb-ev-gray")]
    [InlineData("??", "wb-ev-gray")]
    public void 事件类型有对应的展示色(string? eventType, string expected)
    {
        // 流水表与时间线靠这一族着色；映射只留 UiText 这一份（规矩：别在页面里各写各的）
        Assert.Equal(expected, UiText.EventColorClass(eventType));
    }

    [Fact]
    public void 每个事件类型的展示色在样式表里都真有()
    {
        string[] types =
        [
            TaskEventTypes.StatusChanged, TaskEventTypes.PlanSaved, TaskEventTypes.ArtifactAdded,
            TaskEventTypes.ArtifactUpdated, TaskEventTypes.TestReported, TaskEventTypes.DependencyAdded,
            TaskEventTypes.DependencyRemoved, TaskEventTypes.Assigned, TaskEventTypes.Archived,
            TaskEventTypes.Note, TaskEventTypes.Claimed, TaskEventTypes.Released,
            TaskEventTypes.SchedulePinned, TaskEventTypes.Handoff, TaskEventTypes.ReviewRoundOpened,
            TaskEventTypes.ReviewDimensionResult, TaskEventTypes.ReviewRoundClosed,
            TaskEventTypes.ReviewRoundReopened, TaskEventTypes.ReviewFindingsImported,
            TaskEventTypes.ReviewFindingDecided, TaskEventTypes.SpecVerdictResult,
            TaskEventTypes.ReviewDimensionClaimed, TaskEventTypes.SpecVerdictClaimed,
            TaskEventTypes.AgentLaunched, TaskEventTypes.AgentExited, TaskEventTypes.PluginRun,
            TaskEventTypes.MilestoneAssigned, TaskEventTypes.TypeChanged, TaskEventTypes.BranchBound,
            TaskEventTypes.DetailsChanged, TaskEventTypes.DeliveryPacked,
            TaskEventTypes.ArtifactDeprecated, TaskEventTypes.ArtifactRestored,
            TaskEventTypes.DocumentDeprecated, TaskEventTypes.DocumentRestored,
            TaskEventTypes.MemoryProposed, TaskEventTypes.MemoryConfirmed, TaskEventTypes.MemoryRevised,
            TaskEventTypes.MemoryRetired, TaskEventTypes.MemoryRestored, TaskEventTypes.MemorySuperseded,
            TaskEventTypes.MemoryRevisionProposed, TaskEventTypes.MemoryRevisionDecided
        ];
        var css = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Guanfu.Web", "wwwroot", "guanfu.css"));

        // 映射里写了个样式表里没有的类名 = 界面上什么颜色都没有；
        // 反过来样式表里留着没人用的类 = 死 CSS。两头都靠这一条钉住。
        Assert.All(types, type =>
        {
            var cssClass = UiText.EventColorClass(type);
            Assert.StartsWith("wb-ev-", cssClass);
            Assert.Contains($".{cssClass} {{", css);
        });
    }

    [Theory]
    [InlineData(MemoryStatus.Pending, "待确认")]
    [InlineData(MemoryStatus.Active, "使用中")]
    [InlineData(MemoryStatus.Superseded, "已取代")]
    [InlineData(MemoryStatus.Retired, "已收起")]
    public void 记忆的状态有唯一的中文说法(MemoryStatus status, string expected)
    {
        Assert.Equal(expected, UiText.MemoryStatusLabel(status));
        Assert.Equal(expected, UiText.MemoryStatusLabel(status.ToString()));
        Assert.StartsWith("wb-status-", UiText.MemoryStatusClass(status));

        // 中文说法与枚举名都要能认回来：界面上说中文，接口用枚举名
        Assert.True(UiText.TryParseMemoryStatus(expected, out var parsed));
        Assert.Equal(status, parsed);
        Assert.True(UiText.TryParseMemoryStatus(status.ToString(), out var byName));
        Assert.Equal(status, byName);
    }

    [Fact]
    public void 每个记忆类型都有中文说法且都认得回来()
    {
        foreach (var kind in Enum.GetValues<MemoryKind>())
        {
            var text = UiText.MemoryKindLabel(kind);

            Assert.False(string.IsNullOrWhiteSpace(text));
            Assert.NotEqual(kind.ToString(), text);
            Assert.True(UiText.TryParseMemoryKind(text, out var parsed));
            Assert.Equal(kind, parsed);
        }

        // 来源：agent 提议的带上是谁提的
        Assert.Equal("codex 提议", UiText.MemoryOrigin("agent", "codex"));
        Assert.Equal("人写的", UiText.MemoryOrigin("human", null));
    }

    [Theory]
    [InlineData("memory.proposed", "提议记忆")]
    [InlineData("memory.confirmed", "确认记忆")]
    [InlineData("memory.retired", "收起记忆")]
    [InlineData("memory.revision_proposed", "建议修订记忆")]
    public void 记忆的事件类型有中文说法(string eventType, string expected)
    {
        Assert.Equal(expected, UiText.EventType(eventType));
    }

    [Theory]
    [InlineData("guanfu_list_memories", "查看项目记忆")]
    [InlineData("guanfu_get_memory", "读取记忆正文")]
    [InlineData("guanfu_propose_memory", "提议项目记忆")]
    public void 记忆的工具名有中文说法(string tool, string expected)
    {
        Assert.Equal(expected, UiText.Tool(tool));
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Guanfu.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("测试得从仓库里跑：往上找不到 Guanfu.sln");
    }
}
