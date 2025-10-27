using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace TobiiAdvanced
{
    public class LowPassFilter
    {
        private float[] _samples;
        private int _idx;
        private int _filled;
        private float _sum;

        public int Window { get; private set; }
        public float Last { get; private set; }

        public LowPassFilter(int count)
        {
            Window = Math.Max(1, count);
            _samples = new float[Window];
            Reset(0f);
        }

        // Reinitialize filter to a known value (good on reconnect/recenter)
        public void Reset(float value)
        {
            _idx = 0;
            _filled = Window;
            _sum = value * Window;
            Last = value;
            for (int i = 0; i < Window; i++) _samples[i] = value;
        }

        public float FilterValue(float newValue)
        {
            if (float.IsNaN(newValue) || float.IsInfinity(newValue))
                return Last; // ignore junk, keep prior output

            // circular buffer: subtract outgoing, add incoming
            _sum -= _samples[_idx];
            _samples[_idx] = newValue;
            _sum += newValue;

            _idx++;
            if (_idx == Window) _idx = 0;
            if (_filled < Window) _filled++;

            Last = _sum / _filled;     // correct average during warmup
            return Last;
        }
    }
}

