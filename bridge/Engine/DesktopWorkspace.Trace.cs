namespace RoutingStudio;

internal sealed partial class DesktopWorkspace
{
    internal void SetConnectionTrace(Guid id, bool enabled)
    {
        if (enabled && (engine == null || !engine.HasConnection(id)))
            throw new InvalidDataException("连接已结束，请查看已记录的报文；新连接需要重新开启记录。");
        if (!ConnectionTraceStore.Shared.SetEnabled(id, enabled))
            throw new InvalidDataException("当前记录连接已达上限，请先停止其他连接的记录。");
        if (enabled && !engine.HasConnection(id))
        {
            ConnectionTraceStore.Shared.Complete(id);
            throw new InvalidDataException("连接已在开启记录前结束，请选择新连接。");
        }
    }

    internal ConnectionTracePage ReadConnectionTrace(Guid id, long after)
    {
        if (after < 0) throw new InvalidDataException("报文分页位置无效。");
        bool active = engine?.HasConnection(id) == true;
        bool known = active || Connections.Any(item => item.Id == id);
        var page = ConnectionTraceStore.Shared.Read(id, after, limit: 4);
        if (!known && page.items.Length == 0 && page.nextAfter == 0)
            throw new InvalidDataException("该连接已不在历史记录中，请刷新连接列表。");
        return page with { ended = !active };
    }
}
