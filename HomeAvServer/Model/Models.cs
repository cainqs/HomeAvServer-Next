using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace HomeAvServer.Model
{
    internal class Models
    {
    }

    public class ManualRenameModel
    {
        public RenameLocation location { get; set; }
        public RenameLanguage language { get; set; }
        public int episode { get; set; }
        public int avDbId { get; set; }
        public string rootFolder { get; set; }
        public string moveFile { get; set; }
        public string oriFile { get; set; }
    }
}
