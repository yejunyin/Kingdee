using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Kingdee.BOS;
using Kingdee.BOS.Core.DynamicForm.PlugIn;
using Kingdee.BOS.Core.DynamicForm.PlugIn.Args;
using Kingdee.BOS.Core.Metadata;
using Kingdee.BOS.Orm.DataEntity;
using Kingdee.BOS.ServiceHelper;
using Kingdee.BOS.Util;
using log4net;

namespace Ben.HL.Bill.BusinessPlugIn
{
    /// <summary>
    /// 采购退料单保存操作服务插件。
    /// 仅当收料/库存组织为 102，且分录发料仓库为 2010 时推送 WMS。
    /// 推送逻辑复用 PurMtrlReturnPushService 公共服务。
    /// </summary>
    [HotUpdate]
    [Description("采购退料单保存推送WMS-操作服务插件-Ben")]
    public class PurMtrlReturnSaveOpServicePlugIn : AbstractOperationServicePlugIn
    {
        private static readonly ILog _benLog = LogManager.GetLogger("Ben.WMS");
        private readonly WmsApiClient _apiClient = new WmsApiClient();

        private const string FormId = "PUR_MRB";

        public override void AfterExecuteOperationTransaction(AfterExecuteOperationTransaction e)
        {
            base.AfterExecuteOperationTransaction(e);

            if (e.DataEntitys == null || e.DataEntitys.Length == 0)
            {
                return;
            }

            List<long> billIds = new List<long>();
            foreach (DynamicObject obj in e.DataEntitys)
            {
                long id = PurMtrlReturnPushService.GetLong(obj, "Id", "FID");
                if (id > 0 && !billIds.Contains(id))
                {
                    billIds.Add(id);
                }
            }

            if (billIds.Count == 0) return;

            List<DynamicObject> fullBills = LoadFullBills(billIds);
            if (fullBills.Count == 0) return;

            IntegrationConfig config = IntegrationConfig.Load();
            List<string> pushResults = new List<string>();
            int okCount = 0;
            int failCount = 0;
            int skipCount = 0;

            foreach (DynamicObject billObj in fullBills)
            {
                string billNo = DynamicObjectHelper.GetValue(billObj, "BillNo");
                try
                {
                    if (!PurMtrlReturnPushService.NeedPushWms(billObj, this.Context))
                    {
                        skipCount++;
                        pushResults.Add(string.Format("- {0} 跳过(非102组织或无2010拣货仓)", billNo));
                        _benLog.Info(string.Format("采购退料单(操作服务)跳过推送 BillNo={0}：退料组织非102或物料无2010拣货仓", billNo));
                        continue;
                    }

                    PurMtrlReturnAppSaveRequestModel request = PurMtrlReturnPushService.BuildRequest(billObj, this.Context);
                    if (request.FDetailEntity.Count == 0)
                    {
                        skipCount++;
                        pushResults.Add(string.Format("○ {0} 无有效分录，跳过推送", billNo));
                        continue;
                    }

                    string jsonData = PurMtrlReturnPushService.Serialize(request);
                    _benLog.Info(string.Format("采购退料单(操作服务)推送WMS请求报文 BillNo={0}：{1}", billNo, jsonData));

                    string response = _apiClient.PostJson(config.WmsPurMtrlReturnApiUrl, jsonData);
                    _benLog.Info(string.Format("采购退料单(操作服务)推送WMS返回 BillNo={0}：{1}", billNo, response));

                    string msg = ReceiveBillPushService.ParseWmsResponse(response);
                    pushResults.Add(string.Format("✓ {0} 推送WMS成功：{1}", billNo, msg));
                    okCount++;
                }
                catch (Exception ex)
                {
                    _benLog.Error(string.Format("采购退料单(操作服务)推送WMS异常 BillNo={0}", billNo), ex);
                    pushResults.Add(string.Format("✗ {0} 推送WMS失败：{1}", billNo, ex.Message));
                    failCount++;
                }
            }

            OpServiceResultHelper.ShowOperationResult(
                this.OperationResult,
                this.Context,
                "采购退料单推送WMS结果",
                string.Format("成功 {0} 张，失败 {1} 张，跳过 {2} 张，共 {3} 张",
                    okCount, failCount, skipCount, okCount + failCount + skipCount),
                pushResults);
        }

        private List<DynamicObject> LoadFullBills(List<long> billIds)
        {
            List<DynamicObject> fullBills = new List<DynamicObject>();
            try
            {
                FormMetadata meta = MetaDataServiceHelper.GetFormMetaData(this.Context, FormId);
                if (meta != null && meta.BusinessInfo != null)
                {
                    object[] pkArr = billIds.Cast<object>().ToArray();
                    var objs = BusinessDataServiceHelper.Load(this.Context, pkArr, meta.BusinessInfo.GetDynamicObjectType());
                    if (objs != null)
                    {
                        foreach (var obj in objs)
                        {
                            var dyn = obj as DynamicObject;
                            if (dyn != null) fullBills.Add(dyn);
                        }
                    }
                }
            }
            catch (Exception loadEx)
            {
                _benLog.Error("采购退料单(操作服务)加载完整单据异常", loadEx);
            }
            return fullBills;
        }
    }
}
