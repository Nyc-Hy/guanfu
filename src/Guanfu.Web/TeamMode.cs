using Guanfu.Application.Services;

namespace Guanfu.Web;

/// <summary>
/// 这个观复是不是团队形态（建过成员）。
///
/// 界面据此决定摆不摆**只有团队才用得上**的东西：负责人、在谁手上、登录、分派。
/// 没建过成员就是单人形态 —— 一个人带 agent 干活，这些东西只会占地方。
/// 注意它只管**界面摆不摆**：认领、租约、可见性这些机制照旧在跑。
/// </summary>
internal static class TeamMode
{
    /// <summary>
    /// 自己开一个 scope 去问：页面为了避开电路级 DbContext 的冲突都是各开各的 scope（规矩 21），
    /// 这里也别去用电路级那一个。
    /// </summary>
    public static async Task<bool> HasMembersAsync(IServiceScopeFactory scopes)
    {
        using var scope = scopes.CreateScope();

        return await scope.ServiceProvider.GetRequiredService<MemberIdentityResolver>().HasMembersAsync();
    }
}
