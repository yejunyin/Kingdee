using System.Collections.Generic;

namespace Ben.HL.Bill.BusinessPlugIn
{
    /// <summary>
    /// 采购退料单推送WMS的精简请求模型（按行区分 ADJUST_QTY 数量更正 / CLOSE_LINE 整行关闭）
    /// 结构：
    /// {
    ///   "RequestNo": "ERP-ADJ-20261221-0001",
    ///   "Action": "ADJUST_QTY",
    ///   "FID": 173293,
    ///   "FBillNo": "SLTZD202612210001",
    ///   "Reason": "供应商更正送货数量",
    ///   "FDetailEntity": [
    ///     { "FEntryID": 698409, "FOldQty": 100, "FActReceiveQty": 80 },
    ///     { "FEntryID": 698410, "Action": "CLOSE_LINE" }
    ///   ]
    /// }
    /// 注：Action 仅取 FDetailEntity[0].Action（统一行类型，实际同单已按上游单归并）；
    /// 退料数量=收料数量的行置 Action=CLOSE_LINE，FOldQty/FActReceiveQty 留空省略不填。
    /// </summary>
    public class PurMtrlReturnAppSaveRequestModel
    {
        public string RequestNo { get; set; }
        public string Action { get; set; } = "ADJUST_QTY";
        public long FID { get; set; }
        public string FBillNo { get; set; }
        public string Reason { get; set; } = "供应商更正送货数量";
        public List<PurMtrlReturnAppEntryModel> FDetailEntity { get; set; } = new List<PurMtrlReturnAppEntryModel>();
    }

    public class PurMtrlReturnAppEntryModel
    {
        /// <summary>行级动作：ADJUST_QTY=数量更正；CLOSE_LINE=退料数量等于收料数量，整行关闭</summary>
        public string Action { get; set; }

        /// <summary>收料通知单分录内码（关联行 SId），WMS 据此定位原收货分录</summary>
        public int FEntryID { get; set; }

        /// <summary>原收货数量（从收料通知单 ActReceiveQty 回查）；CLOSE_LINE 行留空不填</summary>
        public decimal? FOldQty { get; set; }

        /// <summary>更正后实际收货数量（=原收货数量 - 本次退料数量）；CLOSE_LINE 行留空不填</summary>
        public decimal? FActReceiveQty { get; set; }
    }
}
