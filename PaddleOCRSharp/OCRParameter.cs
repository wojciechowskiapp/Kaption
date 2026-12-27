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
    /// <summary>
    /// OCR recognition parameters
    /// </summary>
    public class OCRParameter
    {
        /// <summary>
        /// Whether to use GPU
        /// </summary>
        public bool use_gpu { get; set; } = false;

        /// <summary>
        /// GPU device ID
        /// </summary>
        public int gpu_id { get; set; } = 0;

        /// <summary>
        /// GPU memory size
        /// </summary>
        public int gpu_mem { get; set; } = 4000;

        /// <summary>
        /// CPU math library thread count
        /// </summary>
        public int cpu_math_library_num_threads { get; set; } = 3;

        /// <summary>
        /// Whether to enable MKLDNN
        /// </summary>
        public bool enable_mkldnn { get; set; } = true;

        /// <summary>
        /// Maximum side length
        /// </summary>
        public int max_side_len { get; set; } = 960;

        /// <summary>
        /// Detection model DB threshold
        /// </summary>
        public float det_db_thresh { get; set; } = 0.3f;

        /// <summary>
        /// Detection model DB box threshold
        /// </summary>
        public float det_db_box_thresh { get; set; } = 0.6f;

        /// <summary>
        /// Detection model DB expansion ratio
        /// </summary>
        public float det_db_unclip_ratio { get; set; } = 2.0f;

        /// <summary>
        /// Whether to use dilation
        /// </summary>
        public bool use_dilation { get; set; } = false;

        /// <summary>
        /// Detection model DB score mode
        /// </summary>
        public bool det_db_score_mode { get; set; } = true;

        /// <summary>
        /// Whether to visualize
        /// </summary>
        public bool visualize { get; set; } = false;

        /// <summary>
        /// Whether to use angle classifier
        /// </summary>
        public bool use_angle_cls { get; set; } = false;

        /// <summary>
        /// Classifier threshold
        /// </summary>
        public float cls_thresh { get; set; } = 0.9f;

        /// <summary>
        /// Classifier batch size
        /// </summary>
        public int cls_batch_num { get; set; } = 1;

        /// <summary>
        /// Recognition model batch size
        /// </summary>
        public int rec_batch_num { get; set; } = 6;

        /// <summary>
        /// Recognition model image height
        /// </summary>
        public int rec_img_h { get; set; } = 48;

        /// <summary>
        /// Recognition model image width
        /// </summary>
        public int rec_img_w { get; set; } = 320;

        /// <summary>
        /// Minimum mean CTC confidence for a recognized text line. PaddleOCR's
        /// visualization helpers conventionally use 0.5 to suppress background noise.
        /// Set to 0 to keep every recognition result.
        /// </summary>
        public float rec_score_thresh { get; set; } = 0.5f;

        /// <summary>
        /// Asked before the GPU engine builds a session for one more row width, with the number it has: false when the
        /// PC has no memory to spare. Null builds always. Must be quick: the engine is held meanwhile.
        /// </summary>
        public System.Func<int, bool> may_add_rec_session { get; set; }

        /// <summary>
        /// Whether to display image visualization result
        /// </summary>
        public bool show_img_vis { get; set; } = false;

        /// <summary>
        /// Whether to use TensorRT
        /// </summary>
        public bool use_tensorrt { get; set; } = false;
    }
}
