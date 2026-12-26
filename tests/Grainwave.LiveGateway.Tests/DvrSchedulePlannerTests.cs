// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Dvr;

namespace Grainwave.LiveGateway.Tests;

public sealed class DvrSchedulePlannerTests
{
    private static readonly DateTimeOffset BaseDay = new(2026, 12, 26, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public void BackToBack_SameChannel_AllowsPaddingOverlapWithoutChanges()
    {
        var now = BaseDay;
        var existing = new ExistingRecordingWindow(
            DispatcharrRecordingId: 1,
            ChannelId: 101,
            ProgrammeStart: BaseDay.AddHours(1),
            ProgrammeEnd: BaseDay.AddHours(2),
            RecordStart: BaseDay.AddHours(1).AddMinutes(-5),
            RecordEnd: BaseDay.AddHours(2).AddMinutes(5),
            IsMovable: true);

        var afterPlan = RecordingSchedulePlanner.Plan(
            new NewRecordingWindow(101, BaseDay.AddHours(2), BaseDay.AddHours(3), PadStartMinutes: 5, PadEndMinutes: 5),
            [existing],
            now);

        Assert.False(afterPlan.IsConflict);
        Assert.Equal(BaseDay.AddHours(2).AddMinutes(-5), afterPlan.RecordStart);
        Assert.Equal(BaseDay.AddHours(3).AddMinutes(5), afterPlan.RecordEnd);
        Assert.Null(afterPlan.Notice);
        Assert.Empty(afterPlan.NeighbourMoves);

        var beforePlan = RecordingSchedulePlanner.Plan(
            new NewRecordingWindow(101, BaseDay.AddMinutes(10), BaseDay.AddHours(1), PadStartMinutes: 5, PadEndMinutes: 5),
            [existing],
            now);

        Assert.False(beforePlan.IsConflict);
        Assert.Equal(BaseDay.AddMinutes(5), beforePlan.RecordStart);
        Assert.Equal(BaseDay.AddHours(1).AddMinutes(5), beforePlan.RecordEnd);
        Assert.Null(beforePlan.Notice);
        Assert.Empty(beforePlan.NeighbourMoves);
    }

    [Fact]
    public void BackToBack_DifferentChannels_NewAfterExisting_TrimsBothToBoundary()
    {
        var now = BaseDay;
        var existing = new ExistingRecordingWindow(
            DispatcharrRecordingId: 10,
            ChannelId: 101,
            ProgrammeStart: BaseDay.AddHours(1),
            ProgrammeEnd: BaseDay.AddHours(2),
            RecordStart: BaseDay.AddHours(1),
            RecordEnd: BaseDay.AddHours(2).AddMinutes(5),
            IsMovable: true);

        var plan = RecordingSchedulePlanner.Plan(
            new NewRecordingWindow(102, BaseDay.AddHours(2), BaseDay.AddHours(3), PadStartMinutes: 5, PadEndMinutes: 5),
            [existing],
            now);

        Assert.False(plan.IsConflict);
        Assert.Equal(BaseDay.AddHours(2), plan.RecordStart);
        Assert.Equal(BaseDay.AddHours(3).AddMinutes(5), plan.RecordEnd);
        Assert.Equal(RecordingNotices.PaddingShortened, plan.Notice);

        var move = Assert.Single(plan.NeighbourMoves);
        Assert.Equal(10, move.DispatcharrRecordingId);
        Assert.Equal(BaseDay.AddHours(1), move.NewRecordStart);
        Assert.Equal(BaseDay.AddHours(2), move.NewRecordEnd);
    }

    [Fact]
    public void BackToBack_DifferentChannels_NewBeforeExisting_TrimsBothToBoundary()
    {
        var now = BaseDay;
        var existing = new ExistingRecordingWindow(
            DispatcharrRecordingId: 11,
            ChannelId: 102,
            ProgrammeStart: BaseDay.AddHours(2),
            ProgrammeEnd: BaseDay.AddHours(3),
            RecordStart: BaseDay.AddHours(2).AddMinutes(-5),
            RecordEnd: BaseDay.AddHours(3),
            IsMovable: true);

        var plan = RecordingSchedulePlanner.Plan(
            new NewRecordingWindow(101, BaseDay.AddHours(1), BaseDay.AddHours(2), PadStartMinutes: 5, PadEndMinutes: 5),
            [existing],
            now);

        Assert.False(plan.IsConflict);
        Assert.Equal(BaseDay.AddHours(1).AddMinutes(-5), plan.RecordStart);
        Assert.Equal(BaseDay.AddHours(2), plan.RecordEnd);
        Assert.Equal(RecordingNotices.PaddingShortened, plan.Notice);

        var move = Assert.Single(plan.NeighbourMoves);
        Assert.Equal(11, move.DispatcharrRecordingId);
        Assert.Equal(BaseDay.AddHours(2), move.NewRecordStart);
        Assert.Equal(BaseDay.AddHours(3), move.NewRecordEnd);
    }

    [Fact]
    public void ThreeInARow_NewInTheMiddle_TrimsBothNeighboursAndNewPadding()
    {
        var now = BaseDay;
        var before = new ExistingRecordingWindow(
            DispatcharrRecordingId: 1,
            ChannelId: 101,
            ProgrammeStart: BaseDay.AddHours(1),
            ProgrammeEnd: BaseDay.AddHours(2),
            RecordStart: BaseDay.AddHours(1),
            RecordEnd: BaseDay.AddHours(2).AddMinutes(5),
            IsMovable: true);
        var after = new ExistingRecordingWindow(
            DispatcharrRecordingId: 2,
            ChannelId: 103,
            ProgrammeStart: BaseDay.AddHours(3),
            ProgrammeEnd: BaseDay.AddHours(4),
            RecordStart: BaseDay.AddHours(3).AddMinutes(-5),
            RecordEnd: BaseDay.AddHours(4),
            IsMovable: true);

        var plan = RecordingSchedulePlanner.Plan(
            new NewRecordingWindow(102, BaseDay.AddHours(2), BaseDay.AddHours(3), PadStartMinutes: 5, PadEndMinutes: 5),
            [before, after],
            now);

        Assert.False(plan.IsConflict);
        Assert.Equal(BaseDay.AddHours(2), plan.RecordStart);
        Assert.Equal(BaseDay.AddHours(3), plan.RecordEnd);
        Assert.Equal(RecordingNotices.PaddingShortened, plan.Notice);
        Assert.Equal(2, plan.NeighbourMoves.Count);

        var beforeMove = Assert.Single(plan.NeighbourMoves, m => m.DispatcharrRecordingId == 1);
        Assert.Equal(BaseDay.AddHours(1), beforeMove.NewRecordStart);
        Assert.Equal(BaseDay.AddHours(2), beforeMove.NewRecordEnd);

        var afterMove = Assert.Single(plan.NeighbourMoves, m => m.DispatcharrRecordingId == 2);
        Assert.Equal(BaseDay.AddHours(3), afterMove.NewRecordStart);
        Assert.Equal(BaseDay.AddHours(4), afterMove.NewRecordEnd);
    }

    [Fact]
    public void RunningEarlierRecording_PushesNewStartAfterProgramme_AndReturnsStartsLate()
    {
        var now = BaseDay.AddMinutes(50);
        var running = new ExistingRecordingWindow(
            DispatcharrRecordingId: 20,
            ChannelId: 101,
            ProgrammeStart: BaseDay,
            ProgrammeEnd: BaseDay.AddHours(1),
            RecordStart: BaseDay,
            RecordEnd: BaseDay.AddHours(1).AddMinutes(5),
            IsMovable: false);

        var plan = RecordingSchedulePlanner.Plan(
            new NewRecordingWindow(102, BaseDay.AddHours(1), BaseDay.AddHours(2), PadStartMinutes: 5, PadEndMinutes: 0),
            [running],
            now);

        Assert.False(plan.IsConflict);
        Assert.Equal(BaseDay.AddHours(1).AddMinutes(5), plan.RecordStart);
        Assert.Equal(BaseDay.AddHours(2), plan.RecordEnd);
        Assert.Equal(RecordingNotices.StartsLate, plan.Notice);
        Assert.Empty(plan.NeighbourMoves);
    }

    [Fact]
    public void StartsLate_WinsOverPaddingShortened_WhenBothApply()
    {
        var now = BaseDay.AddMinutes(50);
        var runningBefore = new ExistingRecordingWindow(
            DispatcharrRecordingId: 21,
            ChannelId: 101,
            ProgrammeStart: BaseDay,
            ProgrammeEnd: BaseDay.AddHours(1),
            RecordStart: BaseDay,
            RecordEnd: BaseDay.AddHours(1).AddMinutes(5),
            IsMovable: false);
        var movableAfter = new ExistingRecordingWindow(
            DispatcharrRecordingId: 22,
            ChannelId: 103,
            ProgrammeStart: BaseDay.AddHours(2),
            ProgrammeEnd: BaseDay.AddHours(3),
            RecordStart: BaseDay.AddHours(2).AddMinutes(-5),
            RecordEnd: BaseDay.AddHours(3),
            IsMovable: true);

        var plan = RecordingSchedulePlanner.Plan(
            new NewRecordingWindow(102, BaseDay.AddHours(1), BaseDay.AddHours(2), PadStartMinutes: 5, PadEndMinutes: 5),
            [runningBefore, movableAfter],
            now);

        Assert.False(plan.IsConflict);
        Assert.Equal(BaseDay.AddHours(1).AddMinutes(5), plan.RecordStart);
        Assert.Equal(BaseDay.AddHours(2), plan.RecordEnd);
        Assert.Equal(RecordingNotices.StartsLate, plan.Notice);

        var move = Assert.Single(plan.NeighbourMoves);
        Assert.Equal(22, move.DispatcharrRecordingId);
        Assert.Equal(BaseDay.AddHours(2), move.NewRecordStart);
    }

    [Fact]
    public void AboutToStartNeighbour_IsTreatedAsNotMovable_InBothDirections()
    {
        var now = BaseDay;

        // Exactly 60 seconds away is not movable; 61 seconds away is movable.
        Assert.False(RecordingSchedulePlanner.IsMovable(RecordingStatuses.Scheduled, now.AddSeconds(60), now));
        Assert.True(RecordingSchedulePlanner.IsMovable(RecordingStatuses.Scheduled, now.AddSeconds(61), now));
        Assert.False(RecordingSchedulePlanner.IsMovable(RecordingStatuses.InProgress, now.AddMinutes(5), now));

        // N after about-to-start E: E is not patched, N starts late.
        var aboutToStartBefore = new ExistingRecordingWindow(
            DispatcharrRecordingId: 30,
            ChannelId: 101,
            ProgrammeStart: now.AddSeconds(30),
            ProgrammeEnd: now.AddMinutes(30),
            RecordStart: now.AddSeconds(30),
            RecordEnd: now.AddMinutes(35),
            IsMovable: RecordingSchedulePlanner.IsMovable(RecordingStatuses.Scheduled, now.AddSeconds(30), now));

        var afterPlan = RecordingSchedulePlanner.Plan(
            new NewRecordingWindow(102, now.AddMinutes(30), now.AddMinutes(60), PadStartMinutes: 5, PadEndMinutes: 0),
            [aboutToStartBefore],
            now);

        Assert.False(afterPlan.IsConflict);
        Assert.Equal(now.AddMinutes(35), afterPlan.RecordStart);
        Assert.Equal(RecordingNotices.StartsLate, afterPlan.Notice);
        Assert.Empty(afterPlan.NeighbourMoves);

        // N before about-to-start E whose early start overlaps N's programme -> conflict.
        var aboutToStartAfter = new ExistingRecordingWindow(
            DispatcharrRecordingId: 31,
            ChannelId: 102,
            ProgrammeStart: now.AddMinutes(5),
            ProgrammeEnd: now.AddMinutes(65),
            RecordStart: now.AddSeconds(30),
            RecordEnd: now.AddMinutes(65),
            IsMovable: RecordingSchedulePlanner.IsMovable(RecordingStatuses.Scheduled, now.AddSeconds(30), now));

        var beforePlan = RecordingSchedulePlanner.Plan(
            new NewRecordingWindow(101, now.AddMinutes(-25), now.AddMinutes(5), PadStartMinutes: 0, PadEndMinutes: 5),
            [aboutToStartAfter],
            now);

        Assert.True(beforePlan.IsConflict);
    }

    [Fact]
    public void RunningEarlierRecordingCoversEntireNewProgramme_ReturnsConflict()
    {
        var now = BaseDay.AddMinutes(50);
        var running = new ExistingRecordingWindow(
            DispatcharrRecordingId: 40,
            ChannelId: 101,
            ProgrammeStart: BaseDay,
            ProgrammeEnd: BaseDay.AddHours(1),
            RecordStart: BaseDay,
            RecordEnd: BaseDay.AddHours(1).AddMinutes(35),
            IsMovable: false);

        // Even with end padding extending past 19:35, nothing of N's 19:00-19:30 programme is left.
        var plan = RecordingSchedulePlanner.Plan(
            new NewRecordingWindow(102, BaseDay.AddHours(1), BaseDay.AddHours(1).AddMinutes(30), PadStartMinutes: 5, PadEndMinutes: 15),
            [running],
            now);

        Assert.True(plan.IsConflict);
    }

    [Fact]
    public void CrossingMidnight_CalculatesTrimAndMovesAcrossDateBoundary()
    {
        var lateEvening = new DateTimeOffset(2026, 12, 26, 22, 0, 0, TimeSpan.Zero);
        var midnight = new DateTimeOffset(2026, 12, 27, 0, 0, 0, TimeSpan.Zero);

        var beforeMidnight = new ExistingRecordingWindow(
            DispatcharrRecordingId: 50,
            ChannelId: 101,
            ProgrammeStart: midnight.AddHours(-1),
            ProgrammeEnd: midnight,
            RecordStart: midnight.AddHours(-1).AddMinutes(-5),
            RecordEnd: midnight.AddMinutes(10),
            IsMovable: true);

        var plan = RecordingSchedulePlanner.Plan(
            new NewRecordingWindow(102, midnight, midnight.AddHours(1), PadStartMinutes: 10, PadEndMinutes: 5),
            [beforeMidnight],
            lateEvening);

        Assert.False(plan.IsConflict);
        Assert.Equal(midnight, plan.RecordStart);
        Assert.Equal(midnight.AddHours(1).AddMinutes(5), plan.RecordEnd);
        Assert.Equal(RecordingNotices.PaddingShortened, plan.Notice);

        var move = Assert.Single(plan.NeighbourMoves);
        Assert.Equal(50, move.DispatcharrRecordingId);
        Assert.Equal(midnight.AddHours(-1).AddMinutes(-5), move.NewRecordStart);
        Assert.Equal(midnight, move.NewRecordEnd);
    }

    [Fact]
    public void RealProgrammeOverlap_ReturnsConflict_EvenOnSameChannel()
    {
        var now = BaseDay;
        var existing = new ExistingRecordingWindow(
            DispatcharrRecordingId: 60,
            ChannelId: 101,
            ProgrammeStart: BaseDay.AddHours(1),
            ProgrammeEnd: BaseDay.AddHours(2),
            RecordStart: BaseDay.AddHours(1),
            RecordEnd: BaseDay.AddHours(2),
            IsMovable: true);

        var sameChannel = RecordingSchedulePlanner.Plan(
            new NewRecordingWindow(101, BaseDay.AddHours(1).AddMinutes(30), BaseDay.AddHours(2).AddMinutes(30), 0, 0),
            [existing],
            now);
        Assert.True(sameChannel.IsConflict);

        var diffChannel = RecordingSchedulePlanner.Plan(
            new NewRecordingWindow(102, BaseDay.AddHours(1).AddMinutes(30), BaseDay.AddHours(2).AddMinutes(30), 0, 0),
            [existing],
            now);
        Assert.True(diffChannel.IsConflict);
    }

    [Fact]
    public void NoPaddingOnEither_BackToBackDifferentChannels_UnchangedBehaviour()
    {
        var now = BaseDay;
        var existing = new ExistingRecordingWindow(
            DispatcharrRecordingId: 70,
            ChannelId: 101,
            ProgrammeStart: BaseDay.AddHours(1),
            ProgrammeEnd: BaseDay.AddHours(2),
            RecordStart: BaseDay.AddHours(1),
            RecordEnd: BaseDay.AddHours(2),
            IsMovable: true);

        var plan = RecordingSchedulePlanner.Plan(
            new NewRecordingWindow(102, BaseDay.AddHours(2), BaseDay.AddHours(3), PadStartMinutes: 0, PadEndMinutes: 0),
            [existing],
            now);

        Assert.False(plan.IsConflict);
        Assert.Equal(BaseDay.AddHours(2), plan.RecordStart);
        Assert.Equal(BaseDay.AddHours(3), plan.RecordEnd);
        Assert.Null(plan.Notice);
        Assert.Empty(plan.NeighbourMoves);
    }

    [Fact]
    public void AlreadyStartedProgramme_ClampsPaddedStartToNow_WithoutPaddingShortenedNotice()
    {
        var now = BaseDay.AddMinutes(15);
        var plan = RecordingSchedulePlanner.Plan(
            new NewRecordingWindow(101, BaseDay, BaseDay.AddHours(1), PadStartMinutes: 5, PadEndMinutes: 5),
            [],
            now);

        Assert.False(plan.IsConflict);
        Assert.Equal(now, plan.RecordStart);
        Assert.Equal(BaseDay.AddHours(1).AddMinutes(5), plan.RecordEnd);
        Assert.Null(plan.Notice);
        Assert.Empty(plan.NeighbourMoves);
    }
}
