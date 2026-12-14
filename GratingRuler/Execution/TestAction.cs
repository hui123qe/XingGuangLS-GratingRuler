namespace GratingRuler.Execution;

public abstract record TestAction;
public sealed record MoveToAction(string Axis, double Target, MotionProfile Profile) : TestAction;
public sealed record WaitStableAction(TimeSpan Duration, string Description) : TestAction;
public sealed record ReportAction(string Phase, string Detail) : TestAction;
public sealed record AcquireAction(MeasurementCapture Capture, MotionProfile Profile) : TestAction;
