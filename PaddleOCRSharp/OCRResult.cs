// Copyright (c) 2021 raoyutian Authors. All Rights Reserved.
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
//
// Changed by qew21 (11 and 12 January 2026, 9 February 2026).
using System;
using System.Collections.Generic;
using System.Drawing;

namespace PaddleOCRSharp
{
    public class OCRResult
    {
        public List<TextBlock> TextBlocks { get; set; }

        public string Text { get; set; }

        public OCRResult()
        {
            TextBlocks = new List<TextBlock>();
            Text = "";
        }
    }

    public class TextBlock
    {
        public string Text { get; set; }

        public float Score { get; set; }

        // Four corners of the text box.
        public PointF[] BoxPoints { get; set; }

        public TextBlock()
        {
            BoxPoints = new PointF[4];
        }
    }
}