namespace Kds.Api.Services;

using Kds.Api.Contracts;
using Kds.Api.Realtime;
using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;

/// <summary>
/// 管理端配置查询（<c>GET /api/Admin/{terminals|stations|tables|dishes}</c>）：一律读内存投影，**0 查库**。
/// </summary>
public sealed class AdminQueryService(MasterSnapshot snapshot, TerminalPresenceService presence)
{
    /// <summary>屏配置列表（<c>IsOnline</c> 取自在线状态服务，是运行态而非配置）。</summary>
    public AdminListResponse<AdminTerminalDto> GetTerminals()
    {
        var items = new List<AdminTerminalDto>();
        foreach (var terminal in snapshot.Terminals.OrderBy(x => x.TerminalCode, StringComparer.Ordinal))
        {
            items.Add(new AdminTerminalDto(
                terminal.Uid,
                terminal.TerminalCode,
                terminal.TerminalName,
                terminal.Type.ToString(),
                terminal.Role?.ToString(),
                terminal.VisibleStages.Stages.OrderBy(stage => stage).Select(stage => stage.ToString()).ToArray(),
                terminal.StationIds.OrderBy(id => id).ToArray(),
                terminal.TableIds.OrderBy(id => id).ToArray(),
                terminal.TableAreaIds.OrderBy(area => area, StringComparer.Ordinal).ToArray(),
                terminal.EnableOperate,
                terminal.IsEnabled,
                terminal.EnableScreenWindowControls,
                terminal.CardRows,
                terminal.ConfigVersion,
                presence.IsOnline(terminal.Uid),
                terminal.EnableVoice,
                terminal.EnableCall,
                terminal.CallRepeatCount,
                terminal.EnablePrint,
                terminal.EnableReprint,
                terminal.PrintPriority,
                terminal.VoiceConflictPolicy));
        }

        return new AdminListResponse<AdminTerminalDto>(ErrorCode.Ok.ToWireName(), items.Count, items);
    }

    /// <summary>档口列表（含 D1 反选规则三列）。</summary>
    public AdminListResponse<AdminStationDto> GetStations()
    {
        var items = new List<AdminStationDto>();
        foreach (var station in snapshot.Stations.OrderBy(x => x.Rule.SortOrder).ThenBy(x => x.Rule.StationId))
        {
            items.Add(new AdminStationDto(
                station.Rule.StationId,
                station.StationCode,
                station.Name,
                station.Rule.SortOrder,
                station.Rule.IsEnabled,
                station.Rule.IncludeTypeIds.OrderBy(id => id).ToArray(),
                station.Rule.ExcludeItemIds.OrderBy(id => id).ToArray(),
                station.Rule.IncludeItemIds.OrderBy(id => id).ToArray()));
        }

        return new AdminListResponse<AdminStationDto>(ErrorCode.Ok.ToWireName(), items.Count, items);
    }

    /// <summary>桌台列表。</summary>
    public AdminListResponse<AdminTableDto> GetTables()
    {
        var items = new List<AdminTableDto>();
        foreach (var table in snapshot.Tables.OrderBy(x => x.SortOrder).ThenBy(x => x.TableCode, StringComparer.Ordinal))
        {
            items.Add(new AdminTableDto(
                table.Uid,
                table.TableCode,
                table.TableName,
                table.AreaName,
                table.SortOrder,
                table.IsEnabled));
        }

        return new AdminListResponse<AdminTableDto>(ErrorCode.Ok.ToWireName(), items.Count, items);
    }

    /// <summary>品项列表（<c>DishTypeName</c> 取内存投影里的品类展示名，循环内 0 查库）。</summary>
    public AdminListResponse<AdminDishDto> GetDishes()
    {
        var items = new List<AdminDishDto>();
        foreach (var dish in snapshot.Dishes.OrderBy(x => x.ItemCode, StringComparer.Ordinal))
        {
            string? dishTypeName = null;
            if (dish.DishTypeId is { } dishTypeId
                && snapshot.TryGetDishTypeName(dishTypeId, out var resolvedName)
                && !string.IsNullOrWhiteSpace(resolvedName))
            {
                dishTypeName = resolvedName;
            }

            items.Add(new AdminDishDto(
                dish.Uid,
                dish.ItemCode,
                dish.Name,
                dish.DishTypeId,
                dish.SaleMode.ToString(),
                dish.QtyStep,
                dish.Unit,
                dish.TotalTimeoutSeconds,
                dish.IsEnabled,
                dish.IsSoldOut,
                dishTypeName));
        }

        return new AdminListResponse<AdminDishDto>(ErrorCode.Ok.ToWireName(), items.Count, items);
    }
}
