using Opc.Ua;
using Opc.Ua.Server;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Measure.Halcon.Demo.OPC_UA
{
    internal class MeasureOpcServer: StandardServer
    {
        internal MeasureNodeManager NodeManager { get; private set; }
        protected override MasterNodeManager CreateMasterNodeManager(IServerInternal server, ApplicationConfiguration configuration)
        {
            NodeManager = new MeasureNodeManager(server, configuration);
                var managers= new List<INodeManager>
                {
                   NodeManager
                };
            return new MasterNodeManager(server, configuration, null, managers.ToArray());
        }
    }
}
