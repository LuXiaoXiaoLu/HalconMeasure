using Measure.Halcon.Demo.Helper;
using Opc.Ua;
using Opc.Ua.Configuration;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Measure.Halcon.Demo.OPC_UA
{
    internal class OpcUaServer
    {
        private DeviceSettings _deviceSettings;

        private string _path;

        private LogHelper _log;

        private MeasureOpcServer _server;

        private ApplicationInstance _application;
       

        private bool _running;

        public OpcUaServer(DeviceSettings deviceSettings, string path, LogHelper log)
        {
            _deviceSettings = deviceSettings;
            _path = path;
            _log = log;
        }

        public async Task<OperationResult> StartAsync()
        {

            try
            {
                _deviceSettings.Load();
                //服务器配置
                var config = new ApplicationConfiguration
                {
                    ApplicationName = "MeasureHalconDemo",
                    ApplicationUri =_deviceSettings.OpcApplicationUri,
                    ApplicationType = ApplicationType.Server,
                    SecurityConfiguration = new SecurityConfiguration
                    {
                        AutoAcceptUntrustedCertificates = false,
                        ApplicationCertificate = new CertificateIdentifier
                        {
                            StoreType = CertificateStoreType.Directory,
                            StorePath = Path.Combine(_path, "own"),
                            SubjectName = "CN=MeasureHalconDemo"
                        },
                        TrustedPeerCertificates = new CertificateTrustList { StoreType = CertificateStoreType.Directory, StorePath = Path.Combine(_path, "trusted") },
                        TrustedIssuerCertificates = new CertificateTrustList { StoreType = CertificateStoreType.Directory, StorePath = Path.Combine(_path, "issuer") },
                        RejectedCertificateStore = new CertificateTrustList { StoreType = CertificateStoreType.Directory, StorePath = Path.Combine(_path, "rejected") }
                    },
                    TransportConfigurations = new TransportConfigurationCollection(),
                    TransportQuotas = new TransportQuotas
                    {
                        OperationTimeout = 15000
                    },
                    ServerConfiguration = new ServerConfiguration
                    {
                        BaseAddresses = { "opc.tcp://localhost:" + _deviceSettings.OpcPort 
                                     
                        },
                        SecurityPolicies ={
                        new ServerSecurityPolicy
                        {
                            SecurityMode=MessageSecurityMode.None,
                            SecurityPolicyUri=SecurityPolicies.None,
                        }
                    }
                    }


                };

                await config.ValidateAsync(ApplicationType.Server, CancellationToken.None);

                _server = new MeasureOpcServer();

                _application = new ApplicationInstance(config, DefaultTelemetry.Create(b => { }));

                await _application.CheckApplicationInstanceCertificatesAsync(true, null, CancellationToken.None);

                await _application.StartAsync(_server);

                _running = true;

                return OperationResult.CreateSuccessResult("OPC UA 服务器启动成功：opc.tcp://localhost:" + _deviceSettings.OpcPort);
            }
            catch (Exception ex)
            {
                _running = false;
                return OperationResult.CreateFailResult("OPC UA 服务器启动失败：" + ex.Message, ex);
            }
           
           
        }

        public OperationResult SetDeviceState(string state)
        {
            if (!_running || _server?.NodeManager == null)
                return OperationResult.CreateFailResult("OPC UA 未启动，状态未发布：" + state);

            _server.NodeManager.SetDeviceState(state);
            return OperationResult.CreateSuccessResult("设备状态已更新：" + state);
        }

        public void Stop()
        {
            if (!_running) return;
            try
            {
                _application?.Stop();
            }
            catch (Exception ex)
            {
                _log?.Error("OPC UA 服务器停止失败：" + ex.Message);
            }
            finally
            {
                _running = false;
            }
        }

    }
}
