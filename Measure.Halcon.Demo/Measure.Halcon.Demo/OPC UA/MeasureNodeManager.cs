using Opc.Ua;
using Opc.Ua.Server;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;


namespace Measure.Halcon.Demo.OPC_UA
{
    internal class MeasureNodeManager: CustomNodeManager2
    {
        BaseDataVariableState _deviceStateNode;
        public MeasureNodeManager(IServerInternal server, ApplicationConfiguration config)
        : base(server, config, new[] { "http://measurehalcon/opcua" })
        {
        }

        public override void CreateAddressSpace(IDictionary<NodeId, IList<IReference>> externalReferences)
        {
            lock (Lock)
            {
                if (!externalReferences.TryGetValue(ObjectIds.ObjectsFolder, out IList<IReference> references)) {
                    externalReferences[ObjectIds.ObjectsFolder] = references = new List<IReference>();
                }

                var device = new BaseObjectState(null)
                {
                    NodeId = new NodeId("MyVisionDevice", NamespaceIndex),
                    BrowseName = new QualifiedName("MyVisionDevice", NamespaceIndex),
                    DisplayName = "MyVisionDevice",
                    TypeDefinitionId = ObjectTypeIds.BaseObjectType,
                    EventNotifier = EventNotifiers.None
                };

                references.Add(new NodeStateReference(ReferenceTypeIds.Organizes, false, device.NodeId));
                device.AddReference(ReferenceTypeIds.Organizes,true,ObjectIds.ObjectsFolder);

                var deviceState = new BaseDataVariableState(device)
                {
                    NodeId = new NodeId("DeviceState", NamespaceIndex),
                    BrowseName = new QualifiedName("DeviceState", NamespaceIndex),
                    DisplayName = "DeviceState",
                    TypeDefinitionId= ObjectTypeIds.BaseObjectType,
                    DataType = DataTypeIds.String,
                    ValueRank=ValueRanks.Scalar,
                    AccessLevel= AccessLevels.CurrentRead,
                    UserAccessLevel=AccessLevels.CurrentRead,
                    Historizing=false,
                    Value="SBY",
                    StatusCode=StatusCodes.Good,
                    Timestamp=DateTime.UtcNow,
                };
                device.AddChild(deviceState);
                AddPredefinedNode(SystemContext, device);

                _deviceStateNode = deviceState;
            }
        }

      public void SetDeviceState(string state)
        {
            lock (Lock)
            {
                _deviceStateNode.Value= state;
                _deviceStateNode.Timestamp= DateTime.UtcNow;
                _deviceStateNode.ClearChangeMasks(SystemContext, false);
            }
        }
    }
}
