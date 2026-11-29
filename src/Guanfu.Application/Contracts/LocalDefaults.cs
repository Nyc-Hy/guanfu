namespace Guanfu.Application.Contracts;

/// <summary>
/// 本机默认地址 —— 只此一处。
///
/// 服务端没人指定监听地址时听它；文档、部署模板与界面里的接入配置都按它写。
/// 以前服务端没有默认值（直接跑发布包会落到 Kestrel 的 5000 端口），
/// 文档里却处处写着 5177 —— 按文档的地址去访问，访问不到。
/// </summary>
public static class LocalDefaults
{
    public const string BaseUrl = "http://127.0.0.1:5177";
}
