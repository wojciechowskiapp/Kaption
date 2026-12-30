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
// Changed by qew21 (12 January 2026, 9 February 2026) and by Kaption (since 17 August 2026).
// Kaption's changes are under the Apache License, Version 2.0, too.
namespace PaddleOCRSharp
{
    public class OCRParameter
    {
        public bool use_gpu { get; set; } = false;

        public int gpu_id { get; set; } = 0;

        public int cpu_math_library_num_threads { get; set; } = 3;

        public bool enable_mkldnn { get; set; } = true;

        public int max_side_len { get; set; } = 960;

        public float det_db_thresh { get; set; } = 0.3f;

        public float det_db_box_thresh { get; set; } = 0.6f;

        public float det_db_unclip_ratio { get; set; } = 2.0f;

        public bool det_db_score_mode { get; set; } = true;

        public bool use_angle_cls { get; set; } = false;

        public int rec_img_h { get; set; } = 48;

        // PaddleOCR uses mean CTC confidence 0.5 to suppress background noise. Zero keeps every line.
        public float rec_score_thresh { get; set; } = 0.5f;

        // Called under the engine lock with the current GPU session count. Return promptly.
        // False postpones another width when memory is tight. Null always allows it.
        public System.Func<int, bool> may_add_rec_session { get; set; }

    }
}
