// Copyright 2024 Kelvin Nishikawa
// 
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
// 
//     http://www.apache.org/licenses/LICENSE-2.0
// 
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

using System;

namespace Wacs.Core.Runtime
{
    /// <summary>
    /// The spare <see cref="Frame"/>s of one <see cref="ExecContext"/>. It is not
    /// thread-safe: a context, with its call stack and operand stack, belongs to
    /// one thread at a time.
    /// </summary>
    internal sealed class FramePool
    {
        private readonly int _maxRetained;
        private int _count;
        private Frame[] _frames;

        public FramePool(int initial, int maxRetained)
        {
            _maxRetained = maxRetained;
            _frames = new Frame[Math.Min(Math.Max(initial, 1), Math.Max(maxRetained, 1))];
            for (; _count < _frames.Length && _count < initial; _count++)
                _frames[_count] = new Frame();
        }

        public Frame Rent()
        {
            int count = _count;
            if (count == 0) return new Frame();

            var frames = _frames;
            var frame = frames[--count];
            frames[count] = null!;
            _count = count;
            return frame;
        }

        /// <summary>Clears the frame and keeps it, unless the pool is full.</summary>
        public void Return(Frame frame)
        {
            frame.Clear();
            int count = _count;
            if (count == _frames.Length)
            {
                if (count >= _maxRetained) return;
                Array.Resize(ref _frames, Math.Min(count * 2, _maxRetained));
            }
            _frames[count] = frame;
            _count = count + 1;
        }
    }
}
