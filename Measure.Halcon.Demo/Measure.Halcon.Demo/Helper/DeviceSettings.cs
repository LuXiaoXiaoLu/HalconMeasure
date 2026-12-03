using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;

namespace Measure.Halcon.Demo.Helper
{
    internal class DeviceSettings
    {
        private const string Section = "OpcUa";
        private const string KeySecurity = "SecurityMode";
        private const string KeyPort = "端口";

        private const string ApplicationUri = "ApplicationUri ";




        private readonly IniStore _store;

        public DeviceSettings(string filePath)
        {
            _store = new IniStore(filePath);
        }

        public int OpcPort
        {
            get { return _store.GetInt(Section, KeyPort, 4840); }
        }
        public string OpcApplicationUri
        {
            get { return _store.GetString(Section, ApplicationUri, $"urn:{Dns.GetHostName()}:MeasureHalconDemo"); }
        }
        public string OpcSecurity
        {
            get { return _store.GetString(Section, KeySecurity, ""); }
        }

        public OperationResult Load()
        {
            return _store.Load();
        }

        public OperationResult Save()
        {
            return _store.Save();
        }
    }
}
