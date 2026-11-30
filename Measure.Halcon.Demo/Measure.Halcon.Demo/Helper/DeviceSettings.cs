using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Measure.Halcon.Demo.Helper
{
    internal class DeviceSettings
    {
        private const string Section = "OpcUa";
        private const string port = "端口";

        private readonly IniStore _store;

        public DeviceSettings(string filePath)
        {
            _store = new IniStore(filePath);
        }

        public string OpcPort
        {
            get { return _store.GetString(Section, port, ""); }
            set { _store.Set(Section, port, value); }
        }

        public OperationResult Load()
        {
            return _store.Load();
        }
    }
}
