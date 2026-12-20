using MouseGesture.Core.Actions;
using MouseGesture.Core.Hooks;
using MouseGesture.Core.Recognition;
using R3;

namespace MouseGesture.Core.Tests;

[TestClass]
public sealed class MiddleClickTriggerTests
{
    private FakeMouseSource _source = null!;
    private RecordingSynthesizer _input = null!;
    private ManualTimeProvider _time = null!;
    private MiddleClickTrigger _trigger = null!;
    private List<IGestureAction> _clicked = null!;
    private IDisposable _sub = null!;

    [TestInitialize]
    public void Init()
    {
        _source = new FakeMouseSource();
        _input = new RecordingSynthesizer();
        _time = new ManualTimeProvider();
        _trigger = new MiddleClickTrigger(_source, new ImmediateQueue(), _input, _time)
        {
            Action = BuiltInActions.TaskView,
        };
        _clicked = new();
        _sub = _trigger.Clicked.Subscribe(_clicked.Add);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _sub.Dispose();
        _trigger.Dispose();
    }

    private bool Down(int x = 100, int y = 100) => _source.Send(MouseEventType.MiddleDown, x, y);
    private bool Up() => _source.Send(MouseEventType.MiddleUp);

    [TestMethod]
    public void QuickClick_RunsAction_SuppressesButton()
    {
        Assert.IsTrue(Down());
        Assert.IsTrue(Up());

        CollectionAssert.AreEqual(new[] { BuiltInActions.TaskView }, _clicked);
        Assert.IsEmpty(_input.Calls);
    }

    [TestMethod]
    public void SmallJitter_StillClick()
    {
        Down();
        Assert.IsFalse(_source.Move(104, 103), "moves are never suppressed");
        Up();

        CollectionAssert.AreEqual(new[] { BuiltInActions.TaskView }, _clicked);
        Assert.IsEmpty(_input.Calls);
    }

    [TestMethod]
    public void NoAction_LeavesButtonUntouched()
    {
        _trigger.Action = null;
        Assert.IsFalse(Down());
        Assert.IsFalse(Up());

        Assert.IsEmpty(_clicked);
        Assert.IsEmpty(_input.Calls);
    }

    [TestMethod]
    public void MovePastDeadZone_PassesThroughForDrag()
    {
        Down();
        Assert.IsFalse(_source.Move(130, 100));
        CollectionAssert.AreEqual(new[] { "down:Middle" }, _input.Calls);

        Assert.IsTrue(Up());
        CollectionAssert.AreEqual(new[] { "down:Middle", "up:Middle" }, _input.Calls);
        Assert.IsEmpty(_clicked);
    }

    [TestMethod]
    public void DeadZone_ScaledByDpi()
    {
        _trigger.DpiScale = (_, _) => 2.0;
        Down();
        _source.Move(115, 100); // inside 20 px
        Up();

        CollectionAssert.AreEqual(new[] { BuiltInActions.TaskView }, _clicked);
    }

    [TestMethod]
    public void LongHold_PassesThrough()
    {
        _trigger.HoldTimeoutMs = 400;
        Down();
        _time.Advance(TimeSpan.FromMilliseconds(400));
        CollectionAssert.AreEqual(new[] { "down:Middle" }, _input.Calls);

        Assert.IsTrue(Up());
        CollectionAssert.AreEqual(new[] { "down:Middle", "up:Middle" }, _input.Calls);
        Assert.IsEmpty(_clicked);
    }

    [TestMethod]
    public void Bypass_LeavesPressUntouched()
    {
        _trigger.ShouldBypass = (_, _) => true;
        Assert.IsFalse(Down());
        Assert.IsFalse(Up());

        Assert.IsEmpty(_clicked);
        Assert.IsEmpty(_input.Calls);
    }

    [TestMethod]
    public void ActionClearedMidHold_StillBalancesUp()
    {
        Down();
        _trigger.Action = null;
        Assert.IsTrue(Up());

        Assert.IsEmpty(_clicked);
        CollectionAssert.AreEqual(new[] { "click:Middle" }, _input.Calls);
    }

    [TestMethod]
    public void LostUp_DuringPassThrough_ReleasedBeforeRestart()
    {
        Down();
        _source.Move(130, 100);
        Assert.IsTrue(Down(), "second press is captured again");
        Up();

        CollectionAssert.AreEqual(new[] { "down:Middle", "up:Middle" }, _input.Calls);
        CollectionAssert.AreEqual(new[] { BuiltInActions.TaskView }, _clicked);
    }

    [TestMethod]
    public void OtherButtons_Ignored()
    {
        Assert.IsFalse(_source.Send(MouseEventType.RightDown));
        Assert.IsFalse(_source.Send(MouseEventType.RightUp));
        Assert.IsEmpty(_clicked);
    }
}
