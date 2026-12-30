using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Kingdee.BOS;
using Kingdee.BOS.Core.DynamicForm.PlugIn.Args;
using Kingdee.BOS.Core.List;
using Kingdee.BOS.Core.List.PlugIn;
using Kingdee.BOS.Core.Metadata;
using Kingdee.BOS.Orm.DataEntity;
using Kingdee.BOS.ServiceHelper;
using Kingdee.BOS.Util;
using log4net;

namespace Ben.HL.Bill.BusinessPlugIn
{
    /// <summary>
    /// 采购退料单(PUR_MRB)列表手动推送WMS插件
    /// 继承 AbstractListPlugIn，在列表中勾选数据后执行 PushWMS 操作触发推送。
    /// 推送逻辑复用 PurMtrlReturnPushService 公共服务。
    /// </summary>
    [HotUpdate]
    [Description("采购退料单列表推送WMS-Ben")]
    public class PushPurMtrlReturnListToWMS : AbstractListPlugIn
    {
        private static readonly ILog _benLog = LogManager.GetLogger("Ben.WMS");
        private readonly WmsApiClient _apiClient = new WmsApiClient();

        private const string FormId = "PUR_MRB";
        private const string PushOperation = "PushWMS";

        public override void AfterDoOperation(AfterDoOperationEventArgs e)
        {
            base.AfterDoOperation(e);

            if (e.Operation == null || !PushOperation.Equals(e.Operation.Operation, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            List<long> billIds = GetSelectedBillIds();
            if (billIds.Count == 0)
            {
                ShowMessage("请先勾选需要推送至WMS的列表数据。", true);
                return;
            }

            List<DynamicObject> bills = LoadBills(billIds);
            if (bills.Count == 0)
            {
                ShowMessage("未加载到可推送的列表单据数据。", true);
                return;
            }

            IntegrationConfig config = IntegrationConfig.Load();
            int okCount = 0;
            int failCount = 0;
            int skipCount = 0;
            var results = new List<string>();

            foreach (DynamicObject billObj in bills)
            {
                string billNo = DynamicObjectHelper.GetValue(billObj, "BillNo");
                try
                {
                    // 列表推送：判断分录物料是否存在拣货仓库2010，且上游单据为收料通知单
                    // （与操作服务插件口径一致：组织102由元数据约束，列表侧只补这两条）
                    if (!PurMtrlReturnPushService.ExistsPickStock2010(billObj, this.Context))
                    {
                        skipCount++;
                        results.Add(string.Format("- {0} 跳过：物料无2010拣货仓", billNo));
                        _benLog.Info(string.Format("采购退料单(列表)跳过推送 BillNo={0}：物料无2010拣货仓", billNo));
                        continue;
                    }

                    if (!PurMtrlReturnPushService.ExistsSrcReceiveLink(billObj))
                    {
                        skipCount++;
                        results.Add(string.Format("- {0} 跳过：上游单据非收料通知单", billNo));
                        _benLog.Info(string.Format("采购退料单(列表)跳过推送 BillNo={0}：上游单据非收料通知单", billNo));
                        continue;
                    }

                    PurMtrlReturnAppSaveRequestModel request = PurMtrlReturnPushService.BuildRequest(billObj, this.Context);
                    if (request.FDetailEntity.Count == 0)
                    {
                        skipCount++;
                        results.Add(string.Format("○ {0} 无有效分录，跳过推送", billNo));
                        continue;
                    }

                    string jsonData = PurMtrlReturnPushService.Serialize(request);
                    _benLog.Info(string.Format("采购退料单(列表)推送WMS请求报文 BillNo={0}：{1}", billNo, jsonData));

                    string response = _apiClient.PostJson(config.WmsPurMtrlReturnApiUrl, jsonData);
                    _benLog.Info(string.Format("采购退料单(列表)推送WMS返回 BillNo={0}：{1}", billNo, response));

                    string msg = ReceiveBillPushService.ParseWmsResponse(response);
                    results.Add(string.Format("✓ {0} 推送成功：{1}", billNo, msg));
                    okCount++;
                }
                catch (Exception ex)
                {
                    failCount++;
                    results.Add(string.Format("✗ {0} 推送失败：{1}", billNo, ex.Message));
                    _benLog.Error(string.Format("采购退料单(列表)推送异常 BillNo={0}", billNo), ex);
                }
            }

            string summary = string.Format("推送至WMS完成：成功 {0} 张，失败 {1} 张，跳过 {2} 张，共 {3} 张",
                okCount, failCount, skipCount, bills.Count);
            ShowMessage(summary + Environment.NewLine + string.Join(Environment.NewLine, results), failCount > 0);
        }

        private List<long> GetSelectedBillIds()
        {
            List<long> billIds = new List<long>();
            ListSelectedRowCollection selectedRows = this.ListView == null ? null : this.ListView.SelectedRowsInfo;
            if (selectedRows == null || selectedRows.Count == 0)
            {
                return billIds;
            }

            foreach (ListSelectedRow row in selectedRows)
            {
                if (row != null && row.PrimaryKeyValue != null)
                {
                    long id;
                    if (long.TryParse(row.PrimaryKeyValue.ToString(), out id) && id > 0 && !billIds.Contains(id))
                    {
                        billIds.Add(id);
                    }
                }
            }
            return billIds;
        }

        private List<DynamicObject> LoadBills(List<long> billIds)
        {
            var result = new List<DynamicObject>();
            try
            {
                FormMetadata meta = MetaDataServiceHelper.GetFormMetaData(this.Context, FormId);
                if (meta == null || meta.BusinessInfo == null)
                {
                    return result;
                }

                object[] pkArr = billIds.Distinct().Cast<object>().ToArray();
                var objs = BusinessDataServiceHelper.Load(this.Context, pkArr, meta.BusinessInfo.GetDynamicObjectType());
                if (objs == null)
                {
                    return result;
                }

                foreach (var obj in objs)
                {
                    DynamicObject dyn = obj as DynamicObject;
                    if (dyn != null)
                    {
                        result.Add(dyn);
                    }
                }
            }
            catch (Exception ex)
            {
                _benLog.Error(string.Format("采购退料单(列表)加载单据异常 FormId={0}", FormId), ex);
            }
            return result;
        }

        private void ShowMessage(string message, bool isError)
        {
            if (this.View != null)
            {
                this.View.ShowMessage(message);
            }
        }
    }
}
