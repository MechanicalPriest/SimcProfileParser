using System;
using System.Text.Json.Serialization;

namespace SimcProfileParser.Model.DataSync
{
    public class FileETag
    {
        public string Filename { get; set; }
        /// <summary>
        /// Where the file was downloaded from
        /// </summary>
        [JsonInclude]
        internal string Url { get; set; }
        public string ETag { get; set; }
        public DateTime LastModified { get; set; }
        public DateTime LastChecked { get; set; }
    }
}
