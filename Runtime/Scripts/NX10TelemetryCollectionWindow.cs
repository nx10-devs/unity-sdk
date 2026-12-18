using NX10Legacy;
using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace NX10Legacy
{
    public class NX10TelemetryCollectionWindow : IDisposable
    {
        public DateTime startTimestamp;
        public string startTimestampISO => startTimestamp
                    .ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

        public List<IInputEvent> inputEvents = new List<IInputEvent>();

        public TimeSpan Offset()
        {
            return NX10SystemClock.UtcNow - startTimestamp;
        }

        public void Dispose()
        {
            EndWindow();
        }

        private void EndWindow()
        {
            inputEvents.Clear();
        }
    }

}
