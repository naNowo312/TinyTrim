// The bar with the two trim handles and the playhead. Knows nothing about video, only seconds.
using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace TinyTrim
{
    public enum Grip { None, Start, End, Playhead }

    public class Timeline : FrameworkElement
    {
        const double Pad = 16, HandleWidth = 12;

        public double Duration, Start, End, Position;
        public event Action<Grip, double> Dragged;

        Grip grip;
        double grabOffset;

        static readonly Brush Track = Frozen("#2A2C31"), Accent = Frozen("#FFB627"), Selected = Frozen("#59491F"), Dark = Frozen("#1B1C1F");
        static readonly Pen Notch = new Pen(Dark, 2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };

        static Brush Frozen(string color)
        {
            var b = (Brush)new BrushConverter().ConvertFromString(color);
            b.Freeze();
            return b;
        }

        double X(double t) { return Pad + (Duration > 0 ? t / Duration : 0) * Math.Max(1, ActualWidth - 2 * Pad); }
        double T(double x) { return Math.Max(0, Math.Min(Duration, (x - Pad) / Math.Max(1, ActualWidth - 2 * Pad) * Duration)); }

        protected override void OnRender(DrawingContext d)
        {
            double h = ActualHeight, top = 8, bottom = h - 8;
            d.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, h));   // makes the whole area clickable
            d.DrawRoundedRectangle(Track, null, new Rect(Pad, top, Math.Max(1, ActualWidth - 2 * Pad), bottom - top), 3, 3);
            if (Duration <= 0) return;

            double s = X(Start), e = X(End);
            d.DrawRectangle(Selected, null, new Rect(s, top, Math.Max(1, e - s), bottom - top));
            d.DrawRectangle(Accent, null, new Rect(s, top, Math.Max(1, e - s), 2));
            d.DrawRectangle(Accent, null, new Rect(s, bottom - 2, Math.Max(1, e - s), 2));
            // Handles sit outside the selection, so they never cover each other or hide the exact edge.
            foreach (double left in new[] { s - HandleWidth, e })
            {
                d.DrawRoundedRectangle(Accent, null, new Rect(left, top, HandleWidth, bottom - top), 3, 3);
                d.DrawLine(Notch, new Point(left + HandleWidth / 2, h / 2 - 6), new Point(left + HandleWidth / 2, h / 2 + 6));
            }
            double p = X(Position);
            d.DrawRoundedRectangle(Brushes.White, null, new Rect(p - 1, 2, 2, h - 4), 1, 1);
            d.DrawEllipse(Brushes.White, null, new Point(p, 4), 4, 4);
        }

        Grip HitGrip(double x)
        {
            if (Duration <= 0) return Grip.None;
            double s = X(Start), e = X(End);
            if (x >= s - HandleWidth - 4 && x <= s) return Grip.Start;
            if (x >= e && x <= e + HandleWidth + 4) return Grip.End;
            return Grip.Playhead;
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            double x = e.GetPosition(this).X;
            grip = HitGrip(x);
            if (grip == Grip.None) return;
            grabOffset = grip == Grip.Start ? x - X(Start) : grip == Grip.End ? x - X(End) : 0;   // no jump when grabbing off-centre
            CaptureMouse();
            if (grip == Grip.Playhead) Drag(x);
            e.Handled = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            double x = e.GetPosition(this).X;
            if (grip != Grip.None) { Drag(x); return; }
            var over = HitGrip(x);
            Cursor = over == Grip.Start || over == Grip.End ? Cursors.SizeWE : Cursors.Arrow;
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) { ReleaseMouseCapture(); }
        protected override void OnLostMouseCapture(MouseEventArgs e) { grip = Grip.None; }

        void Drag(double x) { if (Dragged != null) Dragged(grip, T(x - grabOffset)); }
    }
}
