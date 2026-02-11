using Microsoft.AspNetCore.SignalR;

namespace Acuity.EssModeling.Hubs;

/// <summary>
/// SignalR hub for broadcasting optimization progress events.
/// </summary>
public class OptimizationHub : Hub
{
    // Clients subscribe to a project-specific group
    public async Task JoinProject(string projectId)
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, $"project-{projectId}");
    }

    public async Task LeaveProject(string projectId)
    {
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, $"project-{projectId}");
    }
}
