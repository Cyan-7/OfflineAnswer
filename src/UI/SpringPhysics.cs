namespace OfflineAnswer;

// Apple SwiftUI-style (response, dampingFraction) spring specification.
internal readonly record struct SpringSpec(double Response, double DampingFraction)
{
	internal static readonly SpringSpec Smooth = new(0.34, 0.88);
	internal static readonly SpringSpec Snappy = new(0.24, 0.82);
	internal static readonly SpringSpec Gentle = new(0.42, 0.92);
	internal static readonly SpringSpec Bouncy = new(0.30, 0.72);
}

// Interruptible exact-analytic damped harmonic oscillator (matching Git_Course liquid-glass/engine.js stepSpring).
internal sealed class SpringValue
{
	private const double MaxFrameDt = 0.05;

	public double Value { get; private set; }
	public double Velocity { get; private set; }
	public double Target { get; private set; }
	public SpringSpec Spec { get; set; }
	public bool IsSettled { get; private set; } = true;

	public SpringValue(double initial = 0, SpringSpec? spec = null)
	{
		Value = initial;
		Target = initial;
		Spec = spec ?? SpringSpec.Smooth;
	}

	public void Snap(double value)
	{
		Value = value;
		Target = value;
		Velocity = 0;
		IsSettled = true;
	}

	public void SetTarget(double target, bool immediate = false)
	{
		if (immediate)
		{
			Snap(target);
			return;
		}
		Target = target;
		double scale = Math.Max(1.0, Math.Abs(target));
		if (Math.Abs(Value - Target) < 5e-4 * scale && Math.Abs(Velocity) < 0.005 * scale)
		{
			Value = Target;
			Velocity = 0;
			IsSettled = true;
		}
		else
		{
			IsSettled = false;
		}
	}

	public double Step(double dt)
	{
		if (IsSettled) return Value;

		double clamped = Math.Clamp(dt, 0.0, MaxFrameDt);
		double omega = (2.0 * Math.PI) / Math.Max(0.05, Spec.Response);
		double zeta = Math.Clamp(Spec.DampingFraction, 0.2, 2.0);
		double d = Value - Target;

		double x, v;
		if (zeta > 0.9995)
		{
			// Critically damped closed-form solution.
			double b = Velocity + omega * d;
			double e = Math.Exp(-omega * clamped);
			x = Target + (d + b * clamped) * e;
			v = (Velocity - omega * b * clamped) * e;
		}
		else
		{
			// Underdamped closed-form solution.
			double wd = omega * Math.Sqrt(1.0 - zeta * zeta);
			double b = (Velocity + zeta * omega * d) / wd;
			double e = Math.Exp(-zeta * omega * clamped);
			double cos = Math.Cos(wd * clamped);
			double sin = Math.Sin(wd * clamped);
			double offset = (d * cos + b * sin) * e;
			x = Target + offset;
			v = e * wd * (b * cos - d * sin) - zeta * omega * offset;
		}

		double scale = Math.Max(1.0, Math.Abs(Target));
		bool settled = double.IsNaN(x) || double.IsInfinity(x)
			|| (Math.Abs(x - Target) < 5e-4 * scale && Math.Abs(v) < 0.005 * scale);
		if (settled)
		{
			Value = Target;
			Velocity = 0;
			IsSettled = true;
		}
		else
		{
			Value = x;
			Velocity = v;
			IsSettled = false;
		}
		return Value;
	}
}
