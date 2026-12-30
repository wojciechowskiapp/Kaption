namespace GI_Subtitles.Models
{
    public class HotkeyData
    {
        public int Id { get; set; }
        public bool IsCtrl { get; set; }
        public bool IsShift { get; set; }
        // XmlSerializer reads a missing element in older hotkeySettings.xml files as false.
        public bool IsAlt { get; set; }
        public char SelectedKey { get; set; }
        public string Description { get; set; }
    }
}

