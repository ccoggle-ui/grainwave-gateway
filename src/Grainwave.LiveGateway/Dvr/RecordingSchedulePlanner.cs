// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Grainwave.LiveGateway.Dvr;

internal sealed record NewRecordingWindow(
    int ChannelId,
    DateTimeOffset ProgrammeStart,
    DateTimeOffset ProgrammeEnd,
    int PadStartMinutes,
    int PadEndMinutes);

internal sealed record ExistingRecordingWindow(
    int DispatcharrRecordingId,
    int ChannelId,
    DateTimeOffset ProgrammeStart,
    DateTimeOffset ProgrammeEnd,
    DateTimeOffset RecordStart,
    DateTimeOffset RecordEnd,
    bool IsMovable);

internal sealed record RecordingNeighbourMove(
    int DispatcharrRecordingId,
    DateTimeOffset NewRecordStart,
    DateTimeOffset NewRecordEnd);

internal sealed record RecordingSchedulePlan(
    bool IsConflict,
    DateTimeOffset RecordStart,
    DateTimeOffset RecordEnd,
    string? Notice,
    IReadOnlyList<RecordingNeighbourMove> NeighbourMoves)
{
    public static RecordingSchedulePlan Conflict() =>
        new(true, default, default, null, []);
}

/// <summary>
/// Pure clash and padding-trimming calculation for a single user's active recordings.
/// </summary>
internal static class RecordingSchedulePlanner
{
    public static readonly TimeSpan MovableLeadTime = TimeSpan.FromSeconds(60);

    public static bool IsMovable(string status, DateTimeOffset recordStart, DateTimeOffset now) =>
        string.Equals(status, RecordingStatuses.Scheduled, StringComparison.Ordinal)
        && (recordStart - now) > MovableLeadTime;

    public static RecordingSchedulePlan Plan(
        NewRecordingWindow candidate,
        IReadOnlyList<ExistingRecordingWindow> neighbours,
        DateTimeOffset now)
    {
        var effectiveProgrammeStart = candidate.ProgrammeStart < now ? now : candidate.ProgrammeStart;
        var programmeEnd = candidate.ProgrammeEnd;

        var rawPaddedStart = candidate.ProgrammeStart.AddMinutes(-candidate.PadStartMinutes);
        var paddedStart = rawPaddedStart < now ? now : rawPaddedStart;
        var paddedEnd = programmeEnd.AddMinutes(candidate.PadEndMinutes);

        var recordStart = paddedStart;
        var recordEnd = paddedEnd;

        // Pass 1: check programme overlaps and derive the candidate's final capture window.
        foreach (var existing in neighbours)
        {
            if (existing.ProgrammeStart < programmeEnd && effectiveProgrammeStart < existing.ProgrammeEnd)
            {
                return RecordingSchedulePlan.Conflict();
            }

            if (existing.ChannelId == candidate.ChannelId)
            {
                continue;
            }

            if (existing.RecordStart >= paddedEnd || paddedStart >= existing.RecordEnd)
            {
                continue;
            }

            if (existing.ProgrammeEnd <= effectiveProgrammeStart)
            {
                var minStart = existing.IsMovable ? existing.ProgrammeEnd : existing.RecordEnd;
                if (minStart > recordStart)
                {
                    recordStart = minStart;
                }
            }
            else
            {
                if (existing.RecordStart < programmeEnd)
                {
                    if (!existing.IsMovable)
                    {
                        return RecordingSchedulePlan.Conflict();
                    }

                    if (programmeEnd < recordEnd)
                    {
                        recordEnd = programmeEnd;
                    }
                }
                else if (existing.RecordStart < recordEnd)
                {
                    recordEnd = existing.RecordStart;
                }
            }
        }

        if (recordStart >= programmeEnd || recordEnd <= recordStart)
        {
            return RecordingSchedulePlan.Conflict();
        }

        // Pass 2: trim movable neighbours whose padding still overlaps the final capture window.
        List<RecordingNeighbourMove>? moves = null;
        foreach (var existing in neighbours)
        {
            if (!existing.IsMovable || existing.ChannelId == candidate.ChannelId)
            {
                continue;
            }

            if (existing.ProgrammeEnd <= effectiveProgrammeStart)
            {
                if (existing.RecordEnd > recordStart && recordStart > existing.RecordStart)
                {
                    moves ??= [];
                    moves.Add(new RecordingNeighbourMove(
                        existing.DispatcharrRecordingId,
                        existing.RecordStart,
                        recordStart));
                }
            }
            else
            {
                if (existing.RecordStart < programmeEnd && programmeEnd < existing.RecordEnd)
                {
                    moves ??= [];
                    moves.Add(new RecordingNeighbourMove(
                        existing.DispatcharrRecordingId,
                        programmeEnd,
                        existing.RecordEnd));
                }
            }
        }

        string? notice = null;
        if (recordStart > effectiveProgrammeStart)
        {
            notice = RecordingNotices.StartsLate;
        }
        else if (recordStart > paddedStart || recordEnd < paddedEnd)
        {
            notice = RecordingNotices.PaddingShortened;
        }

        return new RecordingSchedulePlan(
            IsConflict: false,
            RecordStart: recordStart,
            RecordEnd: recordEnd,
            Notice: notice,
            NeighbourMoves: moves is null ? [] : moves);
    }
}
