// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Alex Cooper

using System;
using System.Diagnostics;
using System.Globalization;
using Modstoke.Loader;
using UnityEngine;

namespace Modstoke.Sons
{
    /// <summary>
    /// Collects the mods' young objects a few megabytes at a time while a world is loaded. Server collection on four
    /// heaps let 150-800 MB build up between the runtime's own collections, and every interop wrapper in it has a
    /// finalizer that keeps it alive through one, so such a collection paused the game thread 40-157 ms, wherever the
    /// allocation that started it happened to be.
    /// </summary>
    internal static class ManagedCollections
    {
        private const long BudgetBytes = 4L << 20;
        // A frame in which the game thread allocated this much (a menu built, a console report) was long already. The
        // wrappers it made outlive its collection through their finalizers, into generation 1, so they are finalized
        // and generation 1 collected in that frame too; left there, they came back as a 25-37 ms collection a few
        // seconds later. A worker allocating as much leaves the frame short, and gets only the young collection.
        private const long BurstBytes = 4 * BudgetBytes;
        private const float ReportSeconds = 300f;
        private static long _allocatedAt, _ownAt;
        private static int _collections = -1, _paced, _bursts;
        private static double _longest, _total;
        private static float _reportAt = ReportSeconds;

        // Last in the frame, after every other update, so the frame that went over the budget is the one that pays.
        internal static void Tick()
        {
            var allocated = GC.GetTotalAllocatedBytes();
            var own = GC.GetAllocatedBytesForCurrentThread();
            var collections = GC.CollectionCount(0);
            // A collection the runtime ran itself starts the budget again, and while a world loads the runtime keeps its
            // pace. The pace starts under the cover over a loaded world, so what the load left is collected before the
            // player sees it.
            if (collections != _collections || !WorldReveal.Covered && !GameRuntime.IsWorldLoaded)
            {
                _collections = collections;
                _allocatedAt = allocated;
                _ownAt = own;
                return;
            }
            if (allocated - _allocatedAt >= BudgetBytes)
            {
                var started = Stopwatch.GetTimestamp();
                GC.Collect(0, GCCollectionMode.Forced, blocking: true);
                if (own - _ownAt >= BurstBytes)
                {
                    GC.WaitForPendingFinalizers();
                    GC.Collect(1, GCCollectionMode.Forced, blocking: true);
                    _bursts++;
                }
                var spent = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                _paced++;
                _total += spent;
                _longest = Math.Max(_longest, spent);
                _collections = GC.CollectionCount(0);
                _allocatedAt = GC.GetTotalAllocatedBytes();
                _ownAt = GC.GetAllocatedBytesForCurrentThread();
            }
            if (Time.unscaledTime < _reportAt) return;
            _reportAt = Time.unscaledTime + ReportSeconds;
            if (_paced == 0) return;
            RuntimeEntryPoint.LogSource?.LogInfo(string.Format(CultureInfo.InvariantCulture,
                "Managed collection: {0} young collection(s) every {1} MB allocated in the last {2:0} s, {3} of them after {4} MB "
                + "or more on the game thread, finalized and taken through generation 1, longest {5:0.00} ms, {6:0.0} ms in all.",
                _paced, BudgetBytes >> 20, ReportSeconds, _bursts, BurstBytes >> 20, _longest, _total));
            _paced = _bursts = 0;
            _longest = _total = 0;
        }
    }
}
