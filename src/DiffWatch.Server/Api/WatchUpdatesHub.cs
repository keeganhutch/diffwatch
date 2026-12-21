using DiffWatch.Shared.DTOs;
using Microsoft.AspNetCore.SignalR;

namespace DiffWatch.Server.Api;

public sealed class WatchUpdatesHub : Hub<IWatchUpdatesClient>
{
}
