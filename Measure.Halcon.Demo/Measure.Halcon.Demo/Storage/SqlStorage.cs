using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Measure.Halcon.Demo.Helper;
using Microsoft.Data.SqlClient;
using Serilog;

namespace Measure.Halcon.Demo.Storage
{
    public  class  SqlStorage
    {
        BlockingCollection<MeasureInfo> _measureInfoQueue = new BlockingCollection<MeasureInfo>(50);

        LogHelper _log;

        private readonly SpoolWriter _spool;

        public SqlStorage(LogHelper log)
        {
            _log = log;
            _spool = new SpoolWriter(log);
        }

        private   OperationResult Save(MeasureInfo info)
        {
            const string sql= @"
        INSERT INTO dbo.Measurement
            (WorkpieceId, Judge, NgCode, DiameterMm, RowCenter, ColCenter,
                ElapsedMs, MeasuredAt, ImagePath, OperatorId, ProgramVersion)
            VALUES
                (@WorkpieceId, @Judge, @NgCode, @DiameterMm, @RowCenter, @ColCenter,
                 @ElapsedMs, @MeasuredAt, @ImagePath, @OperatorId, @ProgramVersion);";
            try
            {
                using (SqlConnection conn = new SqlConnection(DbConfig.ConnStr)) { 
                     conn.Open();
                    using (SqlCommand cmd=new SqlCommand(sql,conn))
                    {
                        cmd.Parameters.Add("@WorkpieceId",SqlDbType.NVarChar,64).Value=info.WorkpieceId;
                        cmd.Parameters.Add("@Judge", SqlDbType.Char, 2).Value = info.IsOk ? "OK": "NG";
                        var p = cmd.Parameters.Add("@DiameterMm", SqlDbType.Decimal);
                        p.Precision=10;
                        p.Scale=4;
                        p.Value =(Decimal) info.DiameterMm;

                        p = cmd.Parameters.Add("@RowCenter", SqlDbType.Decimal);
                        p.Precision = 10;
                        p.Scale = 4;
                        p.Value = (Decimal)info.RowCenter;

                        p = cmd.Parameters.Add("@ColCenter", SqlDbType.Decimal);
                        p.Precision = 10;
                        p.Scale = 4;
                        p.Value = (Decimal)info.ColCenter;

                        cmd.Parameters.Add("@MeasuredAt", SqlDbType.DateTime2).Value = DateTime.UtcNow;
                        cmd.Parameters.Add("@NgCode", SqlDbType.NVarChar, 30).Value = DBNull.Value;
                        cmd.Parameters.Add("@ImagePath", SqlDbType.NVarChar, 300).Value = DBNull.Value;
                        cmd.Parameters.Add("@OperatorId", SqlDbType.Int).Value = DBNull.Value;
                        cmd.Parameters.Add("@ElapsedMs", SqlDbType.Int).Value = DBNull.Value;
                        cmd.Parameters.Add("@ProgramVersion", SqlDbType.NVarChar, 50).Value = "1.0.0";

                         cmd.ExecuteNonQuery();
                    }

                }
                return OperationResult.CreateSuccessResult("测量结果已保存");
            }
            catch (SqlException ex) when (ex.Number == 2601 || ex.Number == 2627)
            {
                // 唯一索引 UX_Measurement_WorkpieceId 拦下的重复工件
                return OperationResult.CreateFailResult("工件编号已存在：" + info.WorkpieceId, ex);
            }
            catch (SqlException ex)
            {
                _log.Warn("写库失败，转离线缓存：" + info.WorkpieceId);  
                _spool.Append(info);
                return OperationResult.CreateFailResult($"保存失败({ex.Number})：{ex.Message}", ex);
            }

        }

        public  void Storage(MeasureInfo measureInfo)
        {
            _measureInfoQueue.Add(measureInfo);
        }

        public OperationResult StatrSqlStorageTake()
        {
            try
            {
                Task.Factory.StartNew(() => SqlStorageTake(),TaskCreationOptions.LongRunning);
                return OperationResult.CreateSuccessResult("Sql存储线程启动成功");
            }
            catch (Exception ex)
            {
                return OperationResult.CreateFailResult("Sql存储线程启动失败："+ex.Message,ex);
            }
            
        }

        private void SqlStorageTake()
        {
            foreach (MeasureInfo m in _measureInfoQueue.GetConsumingEnumerable())
            {
                _log.Result(Save(m));
            }
            _log.Info("SQL 存储线程已退出");
        }

        private void SpoolWriter(MeasureInfo info)
        {

        }
    }
}
