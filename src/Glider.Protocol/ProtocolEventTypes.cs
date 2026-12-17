using System.Collections.Frozen;

namespace Glider.Protocol;

public enum EventDirection
{
    ClientToBrain,
    BrainToClient
}

public static class ProtocolEventTypes
{
    public const string SessionCreate = "session.create";
    public const string InputTextAppend = "input.text.append";
    public const string InputAudioEnd = "input.audio.end";
    public const string ComputerCommandResults = "computer.command.results";
    public const string ComputerInputNack = "computer.input.nack";
    public const string TaskActivate = "task.activate";
    public const string TaskDismiss = "task.dismiss";
    public const string TaskFinish = "task.finish";
    public const string ConfirmReply = "confirm.reply";
    public const string ClientState = "client.state";
    public const string MediaFrameMeta = "media.frame.meta";
    public const string LiveStart = "live.start";
    public const string LiveStop = "live.stop";
    public const string AxResult = "ax.result";
    public const string AxElements = "ax.elements";
    public const string MemorySet = "memory.set";
    public const string AnswerInsert = "answer.insert";
    public const string DrawEvent = "draw.event";
    public const string RoutinesSet = "routines.set";

    public const string SessionCreated = "session.created";
    public const string ComputerLabelUpdated = "computer.label.updated";
    public const string ComputerCommands = "computer.commands";
    public const string ComputerSafetyStarted = "computer.safety.started";
    public const string ComputerSafetyFinished = "computer.safety.finished";
    public const string ConfirmRequest = "confirm.request";
    public const string InkDraw = "ink.draw";
    public const string Say = "say";
    public const string TaskUpdated = "task.updated";
    public const string ClockReport = "clock.report";
    public const string Error = "error";
    public const string LiveState = "live.state";
    public const string LiveTranscript = "live.transcript";
    public const string LiveActivity = "live.activity";
    public const string AxQuery = "ax.query";

    public static readonly FrozenSet<string> ClientToBrainEvents = FrozenSet.ToFrozenSet(
    [
        SessionCreate, InputTextAppend, InputAudioEnd, ComputerCommandResults, ComputerInputNack,
        TaskActivate, TaskDismiss, TaskFinish, ConfirmReply, ClientState, MediaFrameMeta,
        LiveStart, LiveStop, AxResult, AxElements, MemorySet, AnswerInsert, DrawEvent, RoutinesSet
    ]);

    public static readonly FrozenSet<string> BrainToClientEvents = FrozenSet.ToFrozenSet(
    [
        SessionCreated, ComputerLabelUpdated, ComputerCommands, ComputerSafetyStarted,
        ComputerSafetyFinished, ConfirmRequest, InkDraw, Say, TaskUpdated, ClockReport, Error,
        LiveState, LiveTranscript, LiveActivity, AxQuery
    ]);

    public static bool TryGetDirection(string? eventType, out EventDirection direction)
    {
        if (eventType is not null && ClientToBrainEvents.Contains(eventType))
        {
            direction = EventDirection.ClientToBrain;
            return true;
        }

        if (eventType is not null && BrainToClientEvents.Contains(eventType))
        {
            direction = EventDirection.BrainToClient;
            return true;
        }

        direction = default;
        return false;
    }

    public static bool IsClientToBrain(string? eventType) =>
        eventType is not null && ClientToBrainEvents.Contains(eventType);

    public static bool IsBrainToClient(string? eventType) =>
        eventType is not null && BrainToClientEvents.Contains(eventType);
}
